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
# The caller's user is a stub too (STUB_UID, 1000 unless a test says 0), so the run is the same for root and for a user.
cat > "$stubs/id" <<'SH'
#!/usr/bin/env bash
if [[ "$*" == "-u postgres" ]]; then [[ -z "${STUB_NO_POSTGRES:-}" ]] && echo 102; exit; fi
echo "${STUB_UID:-1000}"
SH
# runuser: records what runs as which user, then runs it.
cat > "$stubs/runuser" <<'SH'
#!/usr/bin/env bash
[[ "$1" == "-u" && "$3" == "--" ]] || exit 64
echo "$2: ${*:4}" >> "$STUB_RUNUSER_LOG"
[[ "$4" == "test" && -n "${STUB_UNREACHABLE:-}" ]] && exit 1
shift 3
exec "$@"
SH
# shellcheck disable=SC2016 # the stub expands them when it runs
printf '#!/usr/bin/env bash\necho "chown $*" >> "$STUB_RUNUSER_LOG"\n' > "$stubs/chown"
export STUB_RUNUSER_LOG="$work/runuser.log"
: > "$STUB_RUNUSER_LOG"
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

# Interrupted while the cluster is being made or started: the server is stopped and the folder deleted all the same. The stubs
# signal the script itself; pg_ctl start leaves a "server" (its pid file) behind, as an interrupted start does.
mkdir -p "$work/cut-bin" "$work/cut-tmp"
cp "$stubs"/* "$work/cut-bin/"
cat > "$work/cut-bin/initdb" <<'SH'
#!/usr/bin/env bash
mkdir -p "$2"; echo 18 > "$2/PG_VERSION"
[[ "$STUB_CUT" != initdb ]] || kill -s "$STUB_SIGNAL" "$PPID"
SH
cat > "$work/cut-bin/pg_ctl" <<'SH'
#!/usr/bin/env bash
echo "pg_ctl ${*: -1}" >> "$STUB_PG_LOG"
if [[ "${*: -1}" == start ]]; then echo 1 > "$2/postmaster.pid"; kill -s "$STUB_SIGNAL" "$PPID"; else rm -f "$2/postmaster.pid"; fi
SH
chmod +x "$work/cut-bin"/*
export STUB_PG_LOG="$work/pg.log"
cut_run() { # <initdb | start> <signal>
  : > "$STUB_PG_LOG"
  rm -f -- "$work/args"
  status=0
  out="$(cd "$repository_root" && PATH="$work/cut-bin:$PATH" PG_BIN="$work/cut-bin" STUB_ARGS="$work/args" STUB_CUT="$1" STUB_SIGNAL="$2" \
    TMPDIR="$work/cut-tmp" bash "$tool" FooTests 2>&1)" || status=$?
}
if ! command -v cygpath >/dev/null 2>&1; then # the stubs' arguments are Windows paths there
  cut_run initdb TERM
  assert_eq "143 " "$status $(ls -A "$work/cut-tmp")" "interrupted in initdb: the folder is deleted, exit 143"
  assert_eq "" "$(cat "$STUB_PG_LOG")" "and nothing was started"
  for signal in TERM HUP; do
    cut_run start "$signal"
    assert_eq "pg_ctl start pg_ctl stop" "$(tr '\n' ' ' < "$STUB_PG_LOG" | sed 's/ $//')" "interrupted ($signal) in pg_ctl start: the server is stopped"
    assert_eq "" "$(ls -A "$work/cut-tmp")" "and the folder is deleted"
    assert_eq "no" "$([[ -e "$work/args" ]] && echo yes || echo no)" "dotnet test is not reached"
  done
  PG_KEEP=1 cut_run start TERM
  assert_contains "$(cat "$STUB_PG_LOG")" "pg_ctl stop" "PG_KEEP=1, interrupted in the start: the server is stopped"
  assert_eq 1 "$(grep -c "Cluster kept (stopped) in $work/cut-tmp/marketplacehub-pg\." <<<"$out")" "the folder is kept and named once"
  assert_eq 1 "$(find "$work/cut-tmp" -maxdepth 1 -name 'marketplacehub-pg.*' | wc -l | tr -d ' ')" "(it is there)"
fi

# As root the cluster's commands run as the postgres user (initdb refuses root); an ordinary user runs them directly.
STUB_TRX="$(trx one Ns.FooTests.A)"
STUB_STATUS=0
assert_eq "" "$(cat "$STUB_RUNUSER_LOG")" "an ordinary user's runs never switch user"
if ! command -v cygpath >/dev/null 2>&1; then
  mkdir -p "$work/root-tmp"
  export STUB_UID=0 TMPDIR="$work/root-tmp"
  run FooTests
  log="$(cat "$STUB_RUNUSER_LOG")"
  assert_eq 0 "$status" "root: the run succeeds"
  assert_contains "$log" "chown postgres $work/root-tmp/marketplacehub-pg." "root: the temporary folder is given to postgres"
  assert_contains "$log" "postgres: $stubs/initdb -D " "root: initdb runs as postgres"
  assert_contains "$log" " start" "root: the cluster starts as postgres"
  assert_contains "$log" " -m immediate -w stop" "root: and is stopped as postgres"
  assert_not_contains "$log" "dotnet" "root: dotnet test itself does not switch user"
  assert_eq "" "$(ls -A "$TMPDIR")" "root: the temporary folder is deleted"

  rm -f -- "$work/args"
  STUB_NO_POSTGRES=1 run FooTests
  assert_eq 1 "$status" "root without a postgres user: exit 1"
  assert_contains "$out" 'there is no "postgres" user' "and says so"
  STUB_UNREACHABLE=1 run FooTests
  assert_eq 1 "$status" "root with a folder postgres cannot reach: exit 1"
  assert_contains "$out" "set TMPDIR to a folder it can" "and says what to set"
  assert_eq "" "$(ls -A "$TMPDIR")" "neither leaves a temporary folder"
  assert_eq "no" "$([[ -e "$work/args" ]] && echo yes || echo no)" "neither reaches dotnet test"
fi

finish "test-test-pg"
