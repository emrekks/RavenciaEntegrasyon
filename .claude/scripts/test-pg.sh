#!/usr/bin/env bash
# Runs the PostgreSQL-backed backend tests of the classes you touched against a throwaway PostgreSQL cluster, the way
# Validate's backend-postgres lanes do, so a broken golden or query shows up before the 20-minute CI run. No Docker: it
# uses the PostgreSQL binaries already on the machine (PATH, PG_BIN, or C:/Program Files/PostgreSQL/<n>/bin), makes a
# new cluster in a temporary folder on a free port bound to 127.0.0.1, and deletes it at the end. The system's own
# PostgreSQL service and its data directory are never touched.
#   bash .claude/scripts/test-pg.sh OrderIngestionGoldenPostgreSqlTests [MoreTests ...] [-- extra dotnet test args]
#   bash .claude/scripts/test-pg.sh --filter "Category=PostgreSql&FullyQualifiedName~.Invoice" [-- --no-build]
# A class name becomes "Category=PostgreSql&FullyQualifiedName~.<Name>." (several are OR-ed). At the end it prints, per
# name, how many tests and classes it matched, and fails (exit 1) when a name matched no test: a misspelt name would
# otherwise run nothing and still exit 0. A --filter that matches no test fails the same way. PG_KEEP=1 keeps the
# cluster folder for inspection (it is still stopped), with the run's TRX (per-test times) under results/; its path is
# printed. Extra loggers after -- work, a trx one too. Works in Git Bash on Windows and in bash 3.2+ on Linux/macOS.
# As root (a cloud container) the cluster runs as the "postgres" user, because PostgreSQL refuses to run as root; the
# temporary folder must then be one that user can reach (TMPDIR). The migrations need PostgreSQL 18 (uuidv7()).
# A run that was killed outright (no signal to clean up on) leaves its folder behind; the next run deletes such a folder
# when it is over a day old and neither its script nor its server lives. One kept with PG_KEEP=1 stays.
set -Eeuo pipefail

usage() { sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }
filter=""
classes=()
extra=()
while (($#)); do
  case "$1" in
    --filter) [[ $# -ge 2 ]] || usage; filter="$2"; shift 2 ;;
    --) shift; extra=("$@"); break ;;
    -h|--help) usage ;;
    -*) echo "Unknown option $1" >&2; usage ;;
    *) [[ "$1" =~ ^[A-Za-z_][A-Za-z0-9_.]*$ ]] || { echo "Not a class name: $1" >&2; exit 2; }; classes+=("$1"); shift ;;
  esac
done
if [[ -z "$filter" ]]; then
  ((${#classes[@]})) || usage
  terms=()
  for name in "${classes[@]}"; do terms+=("FullyQualifiedName~.${name}."); done
  joined="$(IFS='|'; echo "${terms[*]}")"
  filter="Category=PostgreSql&(${joined})"
fi

# PostgreSQL binaries: PG_BIN, then PATH, then the newest Windows install.
bin="${PG_BIN:-}"
if [[ -z "$bin" ]] && command -v initdb >/dev/null 2>&1; then bin="$(dirname -- "$(command -v initdb)")"; fi
if [[ -z "$bin" ]]; then
  for candidate in /c/Program\ Files/PostgreSQL/*/bin /usr/lib/postgresql/*/bin; do
    [[ -x "$candidate/initdb" || -x "$candidate/initdb.exe" ]] && bin="$candidate"
  done
fi
[[ -n "$bin" ]] || { echo "No PostgreSQL binaries found: install PostgreSQL or set PG_BIN to its bin folder." >&2; exit 1; }
pg() { "$bin/$1" "${@:2}"; }

top="$(git rev-parse --show-toplevel)"
tmp_root="${TMPDIR:-${TEMP:-/tmp}}"
work="$(mktemp -d "$tmp_root/marketplacehub-pg.XXXXXX")"
echo "$$" > "$work/owner"
data="$work/data"
native() { if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi; }

# From here on every end, an interruption at any step too, stops the server and deletes the folder.
starting=""
# shellcheck disable=SC2329 # run by the traps below
cleanup() { # $1 the exit status of a signal; without it the script's own
  status="${1:-$?}"
  trap - EXIT
  trap '' INT TERM HUP # a second Ctrl+C must not cut the cleanup short
  [[ -z "${1:-}" ]] || exec >&2 # a signal can land inside a command whose output is discarded
  if [[ -n "$starting" ]]; then
    # An interrupted start may still be launching the server: its pid file, which "stop" reads, comes a moment later.
    if [[ "$starting" != "done" ]]; then for _ in 1 2 3 4 5 6; do [[ -f "$data/postmaster.pid" ]] && break; sleep 0.5; done; fi
    pg pg_ctl -D "$(native "$data")" -m immediate -w stop >/dev/null 2>&1 || true
  fi
  if [[ "${PG_KEEP:-}" == "1" ]]; then : > "$work/kept"; echo "Cluster kept (stopped) in $work"; else
    # Windows refuses to delete a file a process that is just ending still has open: a few tries.
    for _ in 1 2 3 4 5; do rm -rf -- "$work" 2>/dev/null && break; sleep 1; done
    [[ ! -e "$work" ]] || echo "test-pg: $work could not be deleted; delete it by hand." >&2
  fi
  exit "$status"
}
trap cleanup EXIT
trap 'cleanup 130' INT
trap 'cleanup 143' TERM
trap 'cleanup 129' HUP
# PostgreSQL refuses to run as root: root runs its binaries as the unprivileged "postgres" user, which owns the folder.
if ! command -v cygpath >/dev/null 2>&1 && [[ "$(id -u)" == 0 ]]; then
  as_postgres() { runuser -u postgres -- "$@"; }
  refuse() { echo "test-pg: running as root, and $1" >&2; trap - EXIT; rm -rf -- "$work"; exit 1; }
  command -v runuser >/dev/null 2>&1 || refuse "runuser (util-linux) is missing; run it as an ordinary user instead."
  id -u postgres >/dev/null 2>&1 || refuse "there is no \"postgres\" user to run the cluster as; create it (useradd --system postgres) or run as an ordinary user."
  chown postgres "$work"
  as_postgres test -w "$work" || refuse "the postgres user cannot reach $work; set TMPDIR to a folder it can (e.g. /tmp)."
  as_postgres test -x "$bin/initdb" || refuse "the postgres user cannot run $bin/initdb; set PG_BIN to a folder it can read."
  pg() { as_postgres "$bin/$1" "${@:2}"; }
fi
# The folders killed runs left (see the top): only this script's own names directly in the temporary folder, never a link,
# never one touched in the last day, never one whose script still runs or whose server still answers for its own data
# directory. Anything unclear is left alone, and a folder that cannot be deleted does not stop the run.
sweep_leftovers() {
  local left owner
  for left in "$tmp_root"/marketplacehub-pg.??????; do
    [[ -d "$left" && ! -L "$left" && "$left" != "$work" && "${left##*/}" =~ ^marketplacehub-pg\.[A-Za-z0-9]{6}$ ]] || continue
    [[ ! -e "$left/kept" && -z "$(find "$left" -maxdepth 2 -mmin -1440 -print -quit 2>&1)" ]] || continue
    owner="$(cat "$left/owner" 2>/dev/null || true)"
    if [[ "$owner" =~ ^[0-9]+$ ]] && kill -0 "$owner" 2>/dev/null; then continue; fi
    # 3 is pg_ctl's "no server is running"; a folder without its pid file never had one or stopped it.
    if [[ -e "$left/data/postmaster.pid" ]]; then
      local answer=0
      pg pg_ctl -D "$(native "$left/data")" status >/dev/null 2>&1 || answer=$?
      [[ "$answer" == 3 ]] || continue
    fi
    if rm -rf -- "$left" 2>/dev/null; then echo "test-pg: deleted $left, left by a run that was killed"; fi
  done
  return 0
}
sweep_leftovers
# A free port: ask the OS for one (node is on every machine that builds the web panel; python3 as a fallback).
port="$(node -e 'const s=require("net").createServer();s.listen(0,"127.0.0.1",()=>{console.log(s.address().port);s.close()})' 2>/dev/null \
  || python3 -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')"
echo "PostgreSQL $(pg postgres --version | awk '{print $NF}') from $bin, throwaway cluster on 127.0.0.1:$port"
pg initdb -D "$(native "$data")" -U marketplacehub --auth=trust --encoding=UTF8 --locale=C --no-sync >/dev/null
starting=1
pg pg_ctl -D "$(native "$data")" -l "$(native "$work/server.log")" -w -t 60 \
  -o "-p $port -c listen_addresses=127.0.0.1 -c fsync=off -c synchronous_commit=off -c full_page_writes=off -c max_connections=200" start >/dev/null
starting="done"
pg createdb -h 127.0.0.1 -p "$port" -U marketplacehub marketplacehub_test

export MARKETPLACEHUB_TEST_CONNECTION="Host=127.0.0.1;Port=$port;Database=marketplacehub_test;Username=marketplacehub;Password=development-only"
export FeatureFlags__ExternalWrites="false"
echo "dotnet test --filter \"$filter\""
cd "$top"
results="$work/results"
# The counts below come from a TRX of the run. VSTest keeps only the last TRX logger it is given, so an extra one after --
# (e.g. --logger trx to keep per-test times) replaces this script's own: then every TRX the run writes is read instead.
own_trx=(--logger "trx;LogFileName=test-pg.trx")
previous=""
for arg in ${extra[@]+"${extra[@]}"}; do
  if [[ "$previous" == "--logger" || "$previous" == "-l" ]] && [[ "$arg" == trx* ]] || [[ "$arg" == --logger:trx* || "$arg" == -l:trx* ]]; then own_trx=(); fi
  previous="$arg"
done
test_status=0
dotnet test tests/MarketplaceHub.Application.Tests --filter "$filter" --results-directory "$(native "$results")" \
  ${own_trx[@]+"${own_trx[@]}"} ${extra[@]+"${extra[@]}"} || test_status=$?

# What really ran: every test the TRX lists (passed, failed or skipped), as "Namespace.Class.Method".
ran=()
trx_files=()
if [[ -d "$results" ]]; then
  while IFS= read -r file; do trx_files+=("$file"); done < <(find "$results" -name '*.trx' -type f)
fi
if ((${#trx_files[@]})); then
  while IFS= read -r line; do ran+=("$line"); done < <(
    sed -n 's/.*<TestMethod [^>]*className="\([^"]*\)"[^>]*name="\([^"]*\)".*/\1.\2/p' "${trx_files[@]}")
  if [[ "${PG_KEEP:-}" == "1" ]]; then printf 'TRX kept: %s\n' "${trx_files[@]}"; fi
elif ((test_status)); then
  exit "$test_status" # the build or the run failed before any result was written
fi
summary() { # $1 label, $2 the text a test's full name must contain (empty: every test); fails when nothing matched
  local count=0 test_name seen="" class_list="" class class_count=0
  for test_name in ${ran[@]+"${ran[@]}"}; do
    [[ -z "$2" || "$test_name" == *"$2"* ]] || continue
    count=$((count + 1)); seen+="${test_name%.*}"$'\n'
  done
  # A sorted list instead of an associative array: macOS still ships bash 3.2.
  while IFS= read -r class; do
    [[ -n "$class" ]] || continue
    class_count=$((class_count + 1)); class_list+="${class_list:+, }${class##*.}"
  done < <(printf '%s' "$seen" | sort -u)
  echo "  $1: $count test(s) in $class_count class(es)${class_list:+ ($class_list)}"
  ((count))
}
echo "test-pg: matched tests"
unmatched=()
if ((${#classes[@]})); then
  for name in "${classes[@]}"; do summary "$name" ".${name}." || unmatched+=("$name"); done
else
  summary "--filter" "" || unmatched+=("--filter \"$filter\"")
fi
if ((${#unmatched[@]})); then
  for name in "${unmatched[@]}"; do
    echo "test-pg: $name matched no test, so nothing of it ran; check the name (a test class or namespace segment)." >&2
  done
  exit 1
fi
exit "$test_status"
