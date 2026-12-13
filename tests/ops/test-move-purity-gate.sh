#!/usr/bin/env bash
# .claude/scripts/move-purity-gate.sh and its wiring in Validate: only commits titled as moves are checked, a pure move
# passes, an impure one fails the gate, and the `ops` job of ci.yml runs the script with the pushed range.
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
assert_contains "$out" "is not a pure move" "the failure is explained"

# A refactor commit without C# changes has nothing to compare and passes.
git checkout --quiet -b docs "$base"
echo note > note.txt
git add --all
git commit --quiet -m "refactor: tidy notes"
run_gate 0 "a refactor commit without C# passes" "$base" HEAD

# Titles that say "move" without the refactor: prefix are claims too (seventh scoring, 13 Dec 2026): a plan slice id followed by
# "move", a plain "Move ...", and "(pure move)" anywhere. Each is one impure commit on its own branch from the base.
impure_commit() {
  git checkout --quiet -B "title-check" "$base"
  sed -i 's/return 2;/return 5;/' src/A.cs
  git add --all
  git commit --quiet -m "$1"
}
for subject in "K7: move Two out of A" "I-e: move Two out of A" "Move Two out of A" "Split A into stages (pure move)"; do
  impure_commit "$subject"
  run_gate 1 "an impure commit titled \"$subject\" fails" "$base" HEAD
  assert_contains "$out" "is titled as a move but is not a pure move" "\"$subject\" is explained"
done
# Honest titles of a change that moves and rewires, and words that merely contain "move", are not claims.
for subject in "Re-home Two into B and wire it" "Break Two out of A" "Remove the second number" "Fix: remove Two" "Movement of Two"; do
  impure_commit "$subject"
  run_gate 0 "\"$subject\" is not checked" "$base" HEAD
  assert_contains "$out" "0 move commit(s) checked" "\"$subject\" was not looked at"
done
# A pure move under a plain "Move" title passes.
git checkout --quiet -B "title-check" "$base"
printf 'namespace Demo;\npublic sealed partial class A\n{\n    public int Two() { return 2; }\n}\n' > src/C.cs
printf 'namespace Demo;\npublic sealed partial class A\n{\n    public int One() { return 1; }\n}\n' > src/A.cs
git add --all
git commit --quiet -m "Move Two into its own file"
run_gate 0 "a pure commit titled \"Move ...\" passes" "$base" HEAD
assert_contains "$out" "1 move commit(s) checked, 0 impure" "the pure Move commit was checked"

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

echo "wiring in ci.yml"
ops_job="$(awk '/^  ops:/ { inside = 1; print; next } inside && /^  [A-Za-z0-9_-]+:/ { exit } inside { print }' "$ci")"
assert_contains "$ops_job" "move-purity-gate.sh" "the ops job runs the move-purity gate"
assert_contains "$ops_job" "fetch-depth: 0" "the gate's job has the history it compares"
assert_contains "$ops_job" "PURITY_SKIP_MAIN" "off main only new commits are checked"

finish "test-move-purity-gate"
