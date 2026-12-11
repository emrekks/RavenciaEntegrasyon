#!/usr/bin/env bash
# .claude/scripts/move-purity.sh, the review aid that says whether a "pure move" commit only moved C# code: a real split passes,
# a changed line, a changed count of a repeated line, a renamed identifier and an unbraced-if scope shift are each reported as
# described, against a throwaway repository.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
tool="$repository_root/.claude/scripts/move-purity.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1

repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
cd "$repo"
commit() {
  git add --all
  git commit --quiet -m "$1"
  git rev-parse HEAD
}

# run <expected exit code> <name> <tool args...>: output goes to $out
out=""
run() {
  local expected="$1" name="$2" code=0
  shift 2
  out="$(bash "$tool" "$@" 2>&1)" || code=$?
  assert_eq "$expected" "$code" "$name (exit code)"
}

mkdir -p src
cat > src/Big.cs <<'CS'
using System;
using System.Linq;

namespace Demo;

// The big class before the split.
public sealed class Big
{
    /* a block comment
       over two lines */
    public int Add(int a, int b)
    {
        var url = "http://example.test/a//b";   // a // inside a string is code
        return a + b;
    }

    public int Twice(int a)
    {
        var x = a;
        var x2 = a;
        return x + x2;
    }

    public int Same(int a)
    {
        Touch();
        Touch();
        return a;
    }

    public void Guard(bool allowed, Item item)
    {
        if (allowed)
            item.Status = "Done";
        item.Seen = true;
    }

    private void Touch() { }
}
CS
base="$(commit base)"

echo "a split into two partial files: only wrappers, usings and the word partial differ"
git checkout --quiet -b split
cat > src/Big.cs <<'CS'
using System;

namespace Demo;

public sealed partial class Big
{
    public int Add(int a, int b)
    {
        var url = "http://example.test/a//b";
        return a + b;
    }

    public int Twice(int a)
    {
        var x = a;
        var x2 = a;
        return x + x2;
    }
}
CS
cat > src/Big.Rest.cs <<'CS'
using System.Linq;

namespace Demo;

public sealed partial class Big
{
    public int Same(int a)
    {
        Touch();
        Touch();
        return a;
    }

    public void Guard(bool allowed, Item item)
    {
        if (allowed)
            item.Status = "Done";
        item.Seen = true;
    }

    private void Touch() { }
}
CS
split="$(commit split)"
run 0 "a pure split passes with the three allowances" --allow-using --allow-decl --allow-partial "$base" "$split"
assert_contains "$out" "the code lines are the same" "the result line says so"
run 1 "without --allow-using the added using is a difference" --allow-decl --allow-partial "$base" "$split"
assert_contains "$out" "namespace Demo;" "the added namespace line is shown"
run 1 "without --allow-decl the class lines differ" --allow-using "$base" "$split"
assert_contains "$out" "public sealed class Big" "the old declaration is shown"
assert_contains "$out" "public sealed partial class Big" "the new declaration is shown"
run 0 "--allow-decl alone covers the partial word of a declaration" --allow-using --allow-decl "$base" "$split"
run 0 "the one-revision form compares the commit with its parent" --allow-using --allow-decl --allow-partial "$split"
assert_contains "$out" "$split^" "the parent is the base"

echo "a changed line, a changed count"
git checkout --quiet -b edit "$split"
sed -i 's/return a + b;/return a + b + 1;/' src/Big.cs
edit="$(commit edit)"
run 1 "a changed line is a difference" --allow-using --allow-decl --allow-partial "$base" "$edit"
assert_contains "$out" "return a + b;" "the old line is listed"
assert_contains "$out" "return a + b + 1;" "the new line is listed"
assert_contains "$out" "Only in old" "the old side is labelled"
git checkout --quiet -b count "$split"
sed -i '0,/        Touch();/{//d}' src/Big.Rest.cs
count="$(commit count)"
run 1 "a repeated line that appears once fewer is a difference" --allow-using --allow-decl --allow-partial "$base" "$count"
assert_contains "$out" "Touch();" "the line with the changed count is listed"

echo "comments and blanks never count"
git checkout --quiet -b noise "$split"
sed -i 's/^    public int Twice(int a)/    \/\/ a new comment\n\n\n    public   int   Twice(int a)  \/\* trailing \*\//' src/Big.cs
noise="$(commit noise)"
run 0 "comment and blank-space edits are not differences" --allow-using --allow-decl --allow-partial "$base" "$noise"

echo "renames"
git checkout --quiet -b rename "$split"
sed -i 's/var x2 = a;/var doubled = a;/; s/return x + x2;/return x + doubled;/' src/Big.cs
rename="$(commit rename)"
run 1 "a renamed local is a difference without a map" --allow-using --allow-decl --allow-partial "$base" "$rename"
run 0 "a --rename map makes it pass" --allow-using --allow-decl --allow-partial --rename "x2=doubled" "$base" "$rename"
run 0 "a second map that matches nothing changes nothing" --allow-using --allow-decl --allow-partial --rename "x2=doubled" --rename "nosuchtext=other" "$base" "$rename"
run 1 "a map from the new name to the old one is not applied to the new side" --allow-using --allow-decl --allow-partial --rename "doubled=x2" "$base" "$rename"

echo "unbraced bodies: a line multiset cannot see the scope, the warning does"
git checkout --quiet -b scope "$split"
# the same lines in another order: the unbraced if now governs the other statement
sed -i 's/^            item.Status = "Done";$/            item.Seen = true;/; t; s/^        item.Seen = true;$/        item.Status = "Done";/' src/Big.Rest.cs
scope="$(commit scope)"
run 0 "the swapped statements keep the same lines (the multiset is blind to it)" --allow-using --allow-decl --allow-partial "$base" "$scope"
assert_contains "$out" "WARNING (scope" "the scope warning is printed"
assert_contains "$out" "CHANGED" "the head whose body changed is marked"
assert_contains "$out" 'if (allowed)' "the unbraced head is named"
run 0 "the untouched split has no changed unbraced body" --allow-using --allow-decl --allow-partial "$base" "$split"
assert_contains "$out" "same body as in the old side" "the clean case says every body is the same"
run 0 "--list-braceless lists every unbraced head" --allow-using --allow-decl --allow-partial --list-braceless "$base" "$split"
assert_contains "$out" 'item.Status = "Done";' "the body is shown"

echo "an unbraced head with a condition over two lines is read to its closing parenthesis"
git checkout --quiet -b multi "$base"
cat > src/Multi.cs <<'CS'
class Multi
{
    void M(bool a, bool b, Item item)
    {
        if (a &&
            b)
            item.Done = true;
        item.Seen = true;
    }
}
CS
multi="$(commit multi)"
git checkout --quiet -b multi2 "$multi"
sed -i 's/^            item.Done = true;$/            item.Seen = true;/; t; s/^        item.Seen = true;$/        item.Done = true;/' src/Multi.cs
multi2="$(commit multi2)"
run 0 "swapping the bodies of a two-line condition keeps the multiset" "$multi" "$multi2"
assert_contains "$out" "CHANGED" "the two-line head is reported as changed"
assert_contains "$out" "if (a && b)" "the joined condition is shown"

echo "usage errors"
run 2 "no revision is a usage error"
run 2 "an unknown revision is a usage error" nosuchrev
run 2 "no C# file in the range is a usage error" --path docs/ "$base" "$split"

finish "test-move-purity"
