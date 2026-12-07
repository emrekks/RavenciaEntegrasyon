#!/usr/bin/env bash
# Runs the PostgreSQL-backed backend tests of the classes you touched against a throwaway PostgreSQL cluster, the way
# Validate's backend-postgres lanes do, so a broken golden or query shows up before the 20-minute CI run. No Docker: it
# uses the PostgreSQL binaries already on the machine (PATH, PG_BIN, or C:/Program Files/PostgreSQL/<n>/bin), makes a
# new cluster in a temporary folder on a free port bound to 127.0.0.1, and deletes it at the end. The system's own
# PostgreSQL service and its data directory are never touched.
#   bash .claude/scripts/test-pg.sh OrderIngestionGoldenPostgreSqlTests [MoreTests ...] [-- extra dotnet test args]
#   bash .claude/scripts/test-pg.sh --filter "Category=PostgreSql&FullyQualifiedName~.Invoice" [-- --no-build]
# A class name becomes "Category=PostgreSql&FullyQualifiedName~.<Name>." (several are OR-ed). PG_KEEP=1 keeps the
# cluster folder for inspection (it is still stopped). Works in Git Bash on Windows and in bash on Linux/macOS.
set -Eeuo pipefail

usage() { sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }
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
data="$work/data"
# A free port: ask the OS for one (node is on every machine that builds the web panel; python3 as a fallback).
port="$(node -e 'const s=require("net").createServer();s.listen(0,"127.0.0.1",()=>{console.log(s.address().port);s.close()})' 2>/dev/null \
  || python3 -c 'import socket;s=socket.socket();s.bind(("127.0.0.1",0));print(s.getsockname()[1])')"
native() { if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi; }

started=""
cleanup() {
  status=$?
  if [[ -n "$started" ]]; then pg pg_ctl -D "$(native "$data")" -m immediate -w stop >/dev/null 2>&1 || true; fi
  if [[ "${PG_KEEP:-}" == "1" ]]; then echo "Cluster kept (stopped) in $work"; else rm -rf -- "$work"; fi
  exit "$status"
}
trap cleanup EXIT INT TERM

echo "PostgreSQL $(pg postgres --version | awk '{print $NF}') from $bin, throwaway cluster on 127.0.0.1:$port"
pg initdb -D "$(native "$data")" -U marketplacehub --auth=trust --encoding=UTF8 --locale=C --no-sync >/dev/null
pg pg_ctl -D "$(native "$data")" -l "$(native "$work/server.log")" -w -t 60 \
  -o "-p $port -c listen_addresses=127.0.0.1 -c fsync=off -c synchronous_commit=off -c full_page_writes=off -c max_connections=200" start >/dev/null
started=1
pg createdb -h 127.0.0.1 -p "$port" -U marketplacehub marketplacehub_test

export MARKETPLACEHUB_TEST_CONNECTION="Host=127.0.0.1;Port=$port;Database=marketplacehub_test;Username=marketplacehub;Password=development-only"
export FeatureFlags__ExternalWrites="false"
echo "dotnet test --filter \"$filter\""
cd "$top"
dotnet test tests/MarketplaceHub.Application.Tests --filter "$filter" "${extra[@]}"
