#!/usr/bin/env bash
# .claude/scripts/test-pg.sh: a class name that matches no test fails the run instead of running nothing with exit 0,
# and the per-name counts come from what dotnet test really ran. PostgreSQL and dotnet are stubs here.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
tool="$repository_root/.claude/scripts/test-pg.sh"
echo "test-pg"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
stubs="$work/bin"
mkdir -p "$stubs"
for name in initdb pg_ctl createdb; do printf '#!/usr/bin/env bash\nexit 0\n' > "$stubs/$name"; done
printf '#!/usr/bin/env bash\necho "postgres (PostgreSQL) 18.0"\n' > "$stubs/postgres"
# dotnet: records its arguments, copies $STUB_TRX (when set) to the results folder and exits with $STUB_STATUS. Like VSTest
# it keeps only the last TRX logger: its LogFileName, or a default name.
cat > "$stubs/dotnet" <<'SH'
#!/usr/bin/env bash
printf '%s\n' "$@" > "$STUB_ARGS"
results=""
name=""
while (($#)); do
  [[ "$1" == "--results-directory" ]] && results="$2"
  if [[ "$1" == "--logger" && "${2:-}" == trx* ]]; then name="default.trx"; [[ "$2" == *LogFileName=* ]] && name="${2##*LogFileName=}"; fi
  shift
done
if command -v cygpath >/dev/null 2>&1; then results="$(cygpath -u "$results")"; fi
if [[ -n "${STUB_TRX:-}" && -n "$name" ]]; then mkdir -p "$results"; cp "$STUB_TRX" "$results/$name"; fi
exit "${STUB_STATUS:-0}"
SH
chmod +x "$stubs"/*

trx() { # one TestMethod line per "Namespace.Class.Method" argument, the way VSTest writes them
  local file="$work/$1.trx" full
  shift
  { echo '<TestRun><TestDefinitions>'
    for full in "$@"; do
      printf '<UnitTest name="%s" id="x"><TestMethod codeBase="t.dll" adapterTypeName="executor://xunit" className="%s" name="%s" /></UnitTest>\n' \
        "${full##*.}" "${full%.*}" "${full##*.}"
    done
    echo '</TestDefinitions></TestRun>'; } > "$file"
  echo "$file"
}
run() {
  status=0
  out="$(cd "$repository_root" && PATH="$stubs:$PATH" PG_BIN="$stubs" STUB_ARGS="$work/args" bash "$tool" "$@" 2>&1)" || status=$?
}

export STUB_TRX STUB_STATUS
STUB_TRX="$(trx two Ns.FooTests.A Ns.FooTests.B Ns.FooTestsExtra.C)"
STUB_STATUS=0
run FooTests
assert_eq 0 "$status" "a name that matched tests: exit 0"
assert_contains "$out" "FooTests: 2 test(s) in 1 class(es) (FooTests)" "counts only the class itself, not FooTestsExtra"
assert_contains "$(cat "$work/args")" 'Category=PostgreSql&(FullyQualifiedName~.FooTests.)' "the class becomes a ~.Name. filter"

run FooTests BarTests
assert_eq 1 "$status" "one name matched nothing: exit 1"
assert_contains "$out" "BarTests: 0 test(s) in 0 class(es)" "the unmatched name is counted as zero"
assert_contains "$out" "test-pg: BarTests matched no test" "and named in the error"
assert_not_contains "$out" "test-pg: FooTests matched no test" "the matched one is not"

STUB_TRX="$(trx none)"
run --filter "Category=PostgreSql&FullyQualifiedName~.Nothing"
assert_eq 1 "$status" "a --filter that matched nothing: exit 1"
assert_contains "$(cat "$work/args")" "Category=PostgreSql&FullyQualifiedName~.Nothing" "--filter is passed through unchanged"
STUB_TRX="$(trx one Ns.FooTests.A)"
run --filter "Category=PostgreSql&FullyQualifiedName~.FooTests" -- --no-build
assert_eq 0 "$status" "a --filter that matched: exit 0"
assert_contains "$out" "--filter: 1 test(s) in 1 class(es) (FooTests)" "with its total"
assert_contains "$(cat "$work/args")" "--no-build" "extra arguments still reach dotnet test"

# An extra trx logger (to keep per-test times) replaces the script's own in VSTest: its TRX is read instead (14 Dec 2026 an
# agent's run with -- --logger trx ended "matched no test").
run FooTests -- --logger trx
assert_eq 0 "$status" "an extra --logger trx: exit 0"
assert_contains "$out" "FooTests: 1 test(s) in 1 class(es) (FooTests)" "counted from the extra logger's TRX"
assert_not_contains "$(cat "$work/args")" "LogFileName=test-pg.trx" "the script's own trx logger is left out"
run FooTests -- --logger "console;verbosity=normal"
assert_eq 0 "$status" "an extra non-trx logger: exit 0"
assert_contains "$(cat "$work/args")" "trx;LogFileName=test-pg.trx" "beside the script's own trx logger"
assert_contains "$(cat "$work/args")" "console;verbosity=normal" "which reaches dotnet test too"
mkdir -p "$work/tmp"
out="$(cd "$repository_root" && PATH="$stubs:$PATH" PG_BIN="$stubs" STUB_ARGS="$work/args" TMPDIR="$work/tmp" PG_KEEP=1 bash "$tool" FooTests 2>&1)"
assert_contains "$out" "TRX kept: " "PG_KEEP=1 names the kept TRX"
assert_contains "$(find "$work/tmp" -name test-pg.trx)" "test-pg.trx" "and the TRX is still there"

STUB_STATUS=1
run FooTests
assert_eq 1 "$status" "a failing test still fails the run"
assert_contains "$out" "FooTests: 1 test(s)" "and the counts are printed"
STUB_TRX=""
STUB_STATUS=3
run FooTests
assert_eq 3 "$status" "a build failure (no results) keeps dotnet's exit code"

finish "test-test-pg"
