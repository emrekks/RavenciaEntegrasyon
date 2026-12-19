#!/usr/bin/env bash
# .claude/scripts/move-purity-gate.sh and its wiring in Validate: only commits that claim a pure move ("refactor:" first, or
# "(pure move)") are checked, a pure move passes, an impure one fails the gate; a branch is checked over the same commits its
# push to main will be, and the `ops` job of ci.yml runs the script.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ci="$repository_root/.github/workflows/ci.yml"
echo "move-purity gate"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1

# The gate finds move-purity.sh next to itself: give the throwaway repository copies of both.
repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
cd "$repo"
mkdir -p .claude/scripts src
cp "$repository_root/.claude/scripts/move-purity.sh" "$repository_root/.claude/scripts/move-purity-gate.sh" .claude/scripts/
cat > src/A.cs <<'CS'
namespace Demo;
public sealed class A
{
    public int One() { return 1; }
    public int Two() { return 2; }
}
CS
git add --all
git commit --quiet -m "base"
base="$(git rev-parse HEAD)"

run_gate() {
  local expected="$1" name="$2" code=0
  shift 2
  out="$(bash .claude/scripts/move-purity-gate.sh "$@" 2>&1)" || code=$?
  assert_eq "$expected" "$code" "$name (exit code)"
}

# A pure split of A into A and B.
cat > src/A.cs <<'CS'
namespace Demo;
public sealed partial class A
{
    public int One() { return 1; }
}
CS
cat > src/B.cs <<'CS'
namespace Demo;
public sealed partial class A
{
    public int Two() { return 2; }
}
CS
git add --all
git commit --quiet -m "refactor: split A into two files"
run_gate 0 "a pure refactor commit passes" "$base" HEAD
assert_contains "$out" "1 move commit(s) checked, 0 impure" "the pure commit was checked"

# An impure commit that is not titled refactor: is not looked at.
sed -i 's/return 2;/return 3;/' src/B.cs
git add --all
git commit --quiet -m "Change Two"
run_gate 0 "a non-refactor commit is not checked" "$base" HEAD
assert_contains "$out" "1 move commit(s) checked" "only the refactor commit counts"

# The same change titled refactor: fails the gate.
sed -i 's/return 3;/return 4;/' src/B.cs
git add --all
git commit --quiet -m "refactor(split): move Two"
run_gate 1 "an impure refactor commit fails" "$base" HEAD
assert_contains "$out" "claims a pure move" "the failure is explained"

# A refactor commit without C# changes has nothing to compare and passes.
git checkout --quiet -b docs "$base"
echo note > note.txt
git add --all
git commit --quiet -m "refactor: tidy notes"
run_gate 0 "a refactor commit without C# passes" "$base" HEAD

# Only an explicit claim is checked (19 Dec 2026): "refactor:" / "refactor(scope):" at the start, or "(pure move)" anywhere. Each is
# one impure commit on its own branch from the base.
impure_commit() {
  git checkout --quiet -B "title-check" "$base"
  sed -i 's/return 2;/return 5;/' src/A.cs
  git add --all
  git commit --quiet -m "$1"
}
for subject in "refactor: move Two out of A" "refactor(K7): move Two out of A" "Split A into stages (pure move)" "(pure move) Split A into stages"; do
  impure_commit "$subject"
  run_gate 1 "an impure commit titled \"$subject\" fails" "$base" HEAD
  assert_contains "$out" "claims a pure move" "\"$subject\" is explained"
done
# The word "move" in its plain sense is no claim: the titles that failed the gate in December (the ARC-002 F5a title failed main,
# run 50473705340), slice ids followed by "move", honest titles of a change that moves and rewires, words that contain "move".
for subject in "Move the K-3 offer-mark reset from SaveChanges to the writers (ARC-002 F5a)" "Move shadow review dates" \
  "K7: move Two out of A" "I-e: move Two out of A" "Re-home Two into B and wire it" "Break Two out of A" "Remove the second number" \
  "Fix: remove Two" "Movement of Two" "Refactoring notes: refactor: later"; do
  impure_commit "$subject"
  run_gate 0 "\"$subject\" is not checked" "$base" HEAD
  assert_contains "$out" "0 move commit(s) checked" "\"$subject\" was not looked at"
done
# A pure move under a refactor: title passes.
git checkout --quiet -B "title-check" "$base"
printf 'namespace Demo;\npublic sealed partial class A\n{\n    public int Two() { return 2; }\n}\n' > src/C.cs
printf 'namespace Demo;\npublic sealed partial class A\n{\n    public int One() { return 1; }\n}\n' > src/A.cs
git add --all
git commit --quiet -m "refactor: move Two into its own file"
run_gate 0 "a pure commit titled \"refactor: ...\" passes" "$base" HEAD
assert_contains "$out" "1 move commit(s) checked, 0 impure" "the pure refactor commit was checked"

# A missing base falls back to origin/main; with no origin it is a usage error, not a silent pass.
run_gate 2 "no usable base is an error" "" HEAD

# Commits main already holds (an old impure refactor: commit) do not count off main: a reused branch that fast-forwards from an
# old tip brings them into <base>..<head>. A push to main (PURITY_SKIP_MAIN unset) keeps the plain range.
git checkout --quiet -b reused "$base"
sed -i 's/return 1;/return 11;/' src/A.cs
git add --all
git commit --quiet -m "refactor: old impure commit"
git update-ref refs/remotes/origin/main HEAD
echo more > more.txt
git add --all
git commit --quiet -m "Add notes"
run_gate 1 "an old impure refactor commit counts for a push to main" "$base" HEAD
PURITY_SKIP_MAIN=1 run_gate 0 "off main, commits origin/main already holds are skipped" "$base" HEAD
assert_contains "$out" "0 move commit(s) checked" "none was checked"
sed -i 's/return 11;/return 12;/' src/A.cs
git add --all
git commit --quiet -m "refactor: new impure commit"
PURITY_SKIP_MAIN=1 run_gate 1 "a new impure refactor commit still fails off main" "$base" HEAD

# A branch pushed twice: its first push brought an impure refactor: commit, its second push only a note. Off main the gate checks
# the branch against its merge base with origin/main, the commits its push to main will check, so the second push still fails,
# as main would (before 19 Dec it looked only at the second push's before..sha, passed, and main failed instead: run 50473705340).
git checkout --quiet -B twice "$base"
git update-ref refs/remotes/origin/main "$base"
sed -i 's/return 1;/return 13;/' src/A.cs
git add --all
git commit --quiet -m "refactor: impure commit of the first push"
first_push="$(git rev-parse HEAD)"
echo second > second.txt
git add --all
git commit --quiet -m "Second push: notes"
PURITY_SKIP_MAIN=1 run_gate 1 "off main, a commit of an earlier push is still checked" "$first_push" HEAD
assert_contains "$out" "impure commit of the first push" "the earlier push's commit is named"
run_gate 1 "the push to main checks the same commit" "$base" HEAD
# The same branch without the impure commit passes both ways.
git checkout --quiet -B twice-clean "$base"
echo first > first.txt
git add --all
git commit --quiet -m "First push: notes"
first_push="$(git rev-parse HEAD)"
echo second > second.txt
git add --all
git commit --quiet -m "Second push: notes"
PURITY_SKIP_MAIN=1 run_gate 0 "a clean branch passes off main" "$first_push" HEAD
run_gate 0 "and on main" "$base" HEAD

echo "wiring in ci.yml"
ops_job="$(awk '/^  ops:/ { inside = 1; print; next } inside && /^  [A-Za-z0-9_-]+:/ { exit } inside { print }' "$ci")"
assert_contains "$ops_job" "move-purity-gate.sh" "the ops job runs the move-purity gate"
assert_contains "$ops_job" "fetch-depth: 0" "the gate's job has the history it compares"
assert_contains "$ops_job" "PURITY_SKIP_MAIN" "off main only new commits are checked"

finish "test-move-purity-gate"
