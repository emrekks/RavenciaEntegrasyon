#!/usr/bin/env bash
# .claude/scripts/shadow-code-growth-gate.sh and its wiring in Validate: a measurement family of ShadowCodeRegistryArchitectureTests may
# not grow over its lines at the base (the merge base with main off main), as the MaxLines ceiling held it until 20 Dec 2026; a
# growth passes only with a `Shadow-code-growth: <id> <why>` commit line in the range. Falling, holding and a new family pass.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
ci="$repository_root/.github/workflows/ci.yml"
gate="$repository_root/.claude/scripts/shadow-code-growth-gate.sh"
echo "shadow code growth gate"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1

repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
cd "$repo"
registry=tests/MarketplaceHub.Application.Tests/ArchitectureTests/ShadowCodeRegistryArchitectureTests.cs
mkdir -p "$(dirname "$registry")" src/P src/Q
# The table in the test's own format; $1: more families (after the two below).
table() {
  cat > "$registry" <<CS
public sealed class ShadowCodeRegistryArchitectureTests
{
    private const string Persistence = "src/P/";
    internal static readonly IReadOnlyList<Family> Families =
    [
        new("offer-shadow",
            [Persistence + "OfferShadow.cs", Persistence + "OfferMemory.cs"],
            "purpose", "2.11", "exit",
            new DateOnly(2027, 1, 10), "reason"),
        new("tenant-shadow",
            [Persistence + "TenantFilter*.cs"],
            "purpose", "2.12", "exit",
            new DateOnly(2026, 12, 24), "reason"),${1:-}
    ];
    private static readonly Regex MeasurementName = new("Shadow|Mirror", RegexOptions.IgnoreCase);
}
CS
}
# $1 file, $2 number of lines (the last one without a final newline when $3 is "open").
code() { { seq 1 "$2" | sed 's/^/        line /'; } > "$1"; [[ "${3:-}" != open ]] || truncate -s -1 "$1"; }
commit() { git add --all; git commit --quiet -m "$1"; }

table
code src/P/OfferShadow.cs 300
code src/P/OfferMemory.cs 15
code src/P/TenantFilterShadow.cs 500
code src/P/TenantFilterKnownPaths.cs 35 open
code src/P/Other.cs 50
commit "base"
base="$(git rev-parse HEAD)"

run_gate() {
  local expected="$1" name="$2" code=0
  shift 2
  out="$(bash "$gate" "$@" 2>&1)" || code=$?
  assert_eq "$expected" "$code" "$name (exit code)"
}
branch() { git checkout --quiet -B "$1" "$base"; }

branch unchanged
echo "// a comment" >> src/P/Other.cs
commit "Change code outside the families"
run_gate 0 "nothing grew" "$base" HEAD
assert_contains "$out" "offer-shadow: 315 -> 315 lines" "files of a family are added up"
assert_contains "$out" "tenant-shadow: 535 -> 535 lines" "a pattern's files are added up, a last line without a newline counted"
assert_contains "$out" "0 family(ies) grew" "no growth"

branch lower
code src/P/OfferShadow.cs 280
commit "Move the writer out of the measurement"
run_gate 0 "a family that fell passes, with no number to lower in the table" "$base" HEAD
assert_contains "$out" "offer-shadow: 315 -> 295 lines" "the fall is shown"
assert_eq "" "$(git diff --name-only "$base" HEAD -- "$registry")" "the table was not touched"

# The old protection (MaxLines until 20 Dec 2026): a single line more fails.
branch grow
code src/P/OfferMemory.cs 16
commit "One more measurement line"
run_gate 1 "a family one line over its base fails" "$base" HEAD
assert_contains "$out" "offer-shadow: 315 -> 316 lines (+1), no reason" "the growth is named"
assert_contains "$out" "Shadow-code-growth: offer-shadow" "the failure says how to give the reason"

branch new-file
code src/P/TenantFilterExtra.cs 10
commit "A new file under a family's pattern"
run_gate 1 "a new file that a family's pattern takes in is growth" "$base" HEAD
assert_contains "$out" "tenant-shadow: 535 -> 545 lines (+10), no reason" "the new file counts"

branch explained
code src/P/TenantFilterShadow.cs 507
git add --all
git commit --quiet -m "Tenant filter shadow: seven reviewed known paths" -m "Shadow-code-growth: tenant-shadow seven known paths the shadow would count as unknown"
echo note > note.txt
commit "A later commit of the same push"
run_gate 0 "a growth with its reason line in the range passes" "$base" HEAD
assert_contains "$out" "tenant-shadow: 535 -> 542 lines (+7), explained" "the explained growth is shown"

branch wrong-family
code src/P/TenantFilterShadow.cs 507
git add --all
git commit --quiet -m "Grow the tenant shadow" -m "Shadow-code-growth: offer-shadow a reason for another family"
run_gate 1 "a reason for another family does not explain the growth" "$base" HEAD

branch no-reason
code src/P/TenantFilterShadow.cs 507
git add --all
git commit --quiet -m "Grow the tenant shadow" -m "Shadow-code-growth: tenant-shadow"
run_gate 1 "a reason line without a reason does not count" "$base" HEAD

# A reason given before the range does not explain a later growth.
git checkout --quiet -B old-reason "$base"
git commit --quiet --allow-empty -m "Earlier" -m "Shadow-code-growth: offer-shadow an old reason"
old="$(git rev-parse HEAD)"
code src/P/OfferShadow.cs 310
commit "Grow again"
run_gate 1 "a reason line from before the range does not count" "$old" HEAD

branch new-family
table '
        new("brand-mirror",
            [Persistence + "BrandMirror.cs", "src/Q/BrandMirrorScan.cs"],
            "purpose", "2.13", "exit",
            new DateOnly(2026, 12, 28), "reason"),'
code src/P/BrandMirror.cs 120
code src/Q/BrandMirrorScan.cs 30
commit "New measurement family"
run_gate 0 "a new family with new files enters with its table entry" "$base" HEAD
assert_contains "$out" "brand-mirror: new family, 150 lines" "the new family is shown"

# A family renamed in the table is no way around the gate: its files had lines at the base.
branch renamed
sed -i 's/new("offer-shadow",/new("offer-measurement",/' "$registry"
code src/P/OfferShadow.cs 320
commit "Rename the family and grow it"
run_gate 1 "a renamed family that grew fails" "$base" HEAD
assert_contains "$out" "offer-measurement: 315 -> 335 lines (+20), no reason" "its base is the same files' lines"

# A renamed family that did not grow passes: its files are still watched under the new name.
branch renamed-only
sed -i 's/new("offer-shadow",/new("offer-measurement",/' "$registry"
commit "Rename the family"
run_gate 0 "a renamed family that did not grow passes" "$base" HEAD
assert_contains "$out" "offer-shadow: left the table, 315 lines at the base, none left where no family watches them" "the old name is shown as gone"

# A family leaves the table at its exit (the offer write families, 20 Dec 2026): with its files gone it passes and is shown.
branch exit
sed -i '/new("offer-shadow",/,/new DateOnly(2027, 1, 10), "reason"),/d' "$registry"
git rm --quiet src/P/OfferShadow.cs src/P/OfferMemory.cs
commit "The offer shadow exits"
run_gate 0 "a family that left the table with its files passes" "$base" HEAD
assert_contains "$out" "offer-shadow: left the table, 315 lines at the base, none left where no family watches them" "the exit is shown"
assert_contains "$out" "tenant-shadow: 535 -> 535 lines" "the families that stay are still compared"

# Leaving the table while its files stay takes them out of the gate's sight: that needs a reason line.
branch exit-files-stay
sed -i '/new("offer-shadow",/,/new DateOnly(2027, 1, 10), "reason"),/d' "$registry"
commit "Drop the offer shadow from the table only"
run_gate 1 "a family that left the table while its files stay fails without a reason" "$base" HEAD
assert_contains "$out" "offer-shadow: left the table, 315 of its lines stay where no family watches them, no reason" "the unwatched lines are named"
git commit --quiet --allow-empty -m "Graduate" -m "Shadow-code-growth: offer-shadow its files became the model's permanent code"
run_gate 0 "with its reason line it passes" "$base" HEAD
assert_contains "$out" "offer-shadow: left the table, 315 of its lines stay where no family watches them, explained" "the reason is shown"

# A table the gate cannot read fails as an error, never as "nothing grew".
branch unreadable
sed -i 's/^            \[Persistence + "TenantFilter\*.cs"\],$/            [\n                Persistence + "TenantFilter*.cs"],/' "$registry"
commit "Files over two lines"
run_gate 2 "an unreadable files line is an error" "$base" HEAD
assert_contains "$out" "the files of family tenant-shadow" "the family is named"

# Off main the branch is judged against its merge base with origin/main, however often it was pushed; a usage error otherwise.
branch pushed-twice
code src/P/OfferShadow.cs 301
commit "First push grows the offer shadow"
first="$(git rev-parse HEAD)"
echo note > note.txt
commit "Second push"
git update-ref refs/remotes/origin/main "$base"
run_gate 0 "for a push to main only its own range counts" "$first" HEAD
SHADOW_GATE_OFF_MAIN=1 run_gate 1 "off main the earlier push's growth still counts" "$first" HEAD
run_gate 1 "a new branch's first push (no base) compares with main" "" HEAD
git update-ref -d refs/remotes/origin/main
run_gate 2 "no usable base is an error" "" HEAD

echo "the real table"
cd "$repository_root"
run_gate 0 "the real table parses and compares" HEAD HEAD
for family in tenant-filter-shadow shared-reference-store save-hook-budgets; do
  assert_contains "$out" "  $family: " "the real family $family is read"
done
cd "$repo"

echo "wiring in ci.yml"
ops_job="$(awk '/^  ops:/ { inside = 1; print; next } inside && /^  [A-Za-z0-9_-]+:/ { exit } inside { print }' "$ci")"
assert_contains "$ops_job" "shadow-code-growth-gate.sh" "the ops job runs the growth gate"
assert_contains "$ops_job" "fetch-depth: 0" "the gate's job has the history it compares"
assert_contains "$ops_job" "SHADOW_GATE_OFF_MAIN" "off main the branch is compared with main"

finish "test-shadow-code-growth-gate"
