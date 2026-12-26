#!/usr/bin/env bash
# Read-only look at the live containers: which image each one runs, their state, and their logs.
# Requests go to the server's ravencia-ro command (fixed docker ps / inspect / logs and journalctl reads);
# nothing on the server is changed.
# Usage: run.sh status | run.sh images | run.sh logs <api|worker|caddy|postgres> [--since 30m] [--tail N] [--grep REGEX]
#        run.sh host [--since 6h] | run.sh errors [--since 30m] | run.sh journal <api|worker|caddy|postgres> [--since 30m] [--grep REGEX]
#        run.sh top-queries [N]
set -u
# The address is not in this public repository: .claude/scripts/live-host.sh says where it comes from.
host="$(bash "$(dirname -- "${BASH_SOURCE[0]}")/../../scripts/live-host.sh")" || exit $?
# Default: the read-only ravencia-ro login (key without passphrase, forced command on the server).
# RAVENCIA_SSH_KEY picks another key; another RAVENCIA_SSH_HOST without a key uses the Windows ssh-agent,
# which only Windows OpenSSH can reach (the request then runs through the same ravencia-ro command).
# A connection that never answers or stalls ends instead of blocking forever (a Ship run's Live step hung 44 min on one,
# 21 Dec 2026): 15 s to connect, and the session drops after 30 s without an answer from the server.
alive=(-o ConnectTimeout=15 -o ServerAliveInterval=10 -o ServerAliveCountMax=3)
if [ -n "${RAVENCIA_SSH_KEY:-}" ] || [[ "$host" == ravencia-ro@* ]]; then
  sshx=(ssh -i "${RAVENCIA_SSH_KEY:-$HOME/.ssh/ravencia_ro}" -o IdentitiesOnly=yes -o BatchMode=yes "${alive[@]}")
elif [ -x /c/Windows/System32/OpenSSH/ssh.exe ]; then sshx=(/c/Windows/System32/OpenSSH/ssh.exe -o BatchMode=yes "${alive[@]}")
else sshx=(ssh -o BatchMode=yes "${alive[@]}"); fi

remote() { "${sshx[@]}" "$host" "ravencia-ro $*"; }

usage() { echo "usage: run.sh status | images | host [--since 6h] | logs <api|worker|caddy|postgres> [--since 30m] [--tail N] [--grep REGEX] [--max N] | errors [--since 30m] | journal <service> [--since 30m] [--grep REGEX] [--max N] | top-queries [N]" >&2; exit 2; }

since="30m"; tail_n="-"; pattern=""; max=""
parse_opts() {
  while [ $# -gt 0 ]; do
    case "$1" in
      --since) since="${2:?--since 30m | 2h | 2026-10-31T09:00:00}"; shift 2 ;;
      --tail) tail_n="${2:?--tail N}"; shift 2 ;;
      --grep) pattern="${2:?--grep REGEX}"; shift 2 ;;
      --max) max="${2:?--max N}"; shift 2 ;;
      *) usage ;;
    esac
  done
  [[ "$since" =~ ^[0-9]+[smhd]$ || "$since" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}(T[0-9]{2}:[0-9]{2}(:[0-9]{2})?)?Z?$ ]] || { echo "bad --since: $since" >&2; exit 2; }
  [ "$tail_n" = "-" ] || [[ "$tail_n" =~ ^[0-9]+$ ]] || { echo "bad --tail: $tail_n" >&2; exit 2; }
  [ -z "$max" ] || [[ "$max" =~ ^[0-9]{1,5}$ ]] || { echo "bad --max: $max" >&2; exit 2; }
}
# Refuses an option the request has no place for: dropped silently, the answer would look filtered and not be.
only_opts() {
  local request="$1" allowed=" $2 "
  { [ "$tail_n" = "-" ] || [[ "$allowed" == *" --tail "* ]]; } || { echo "$request does not take --tail" >&2; exit 2; }
  { [ -z "$pattern" ] || [[ "$allowed" == *" --grep "* ]]; } || { echo "$request does not take --grep (use logs <service> --grep REGEX)" >&2; exit 2; }
  { [ -z "$max" ] || [[ "$allowed" == *" --max "* ]]; } || { echo "$request does not take --max" >&2; exit 2; }
}
# The pattern travels base64-encoded, so the server never parses it as shell words.
encoded_pattern() { [ -z "$pattern" ] || printf '%s' "$pattern" | base64 -w0; }
# With --max the pattern slot is always sent ("-" for none), then the line count. --max (lines printed, default 400,
# at most 20000) needs the server's ravencia-ro of 7 Dec 2026 or later; without it the request is the older shape.
pattern_slot() { if [ -n "$pattern" ]; then encoded_pattern; else printf -- '-'; fi; }

case "${1:-}" in
  status) [ $# -eq 1 ] || usage; remote status ;;
  # The image of the running caddy, api and worker, one line each (ship.sh's live check; several copies comma-joined).
  images) [ $# -eq 1 ] || usage; remote images ;;
  host)
    shift; since="6h"; parse_opts "$@"; only_opts host ""
    remote host "$since"
    ;;
  logs)
    svc="${2:-}"; shift 2 2>/dev/null || usage
    case "$svc" in api|worker|caddy|postgres) ;; *) usage ;; esac
    parse_opts "$@"
    if [ -n "$max" ]; then remote logs "$svc" "$since" "$tail_n" "$(pattern_slot)" "$max"
    else remote logs "$svc" "$since" "$tail_n" "$(encoded_pattern)"; fi
    ;;
  errors)
    shift; parse_opts "$@"; only_opts errors ""
    remote errors "$since"
    ;;
  journal)
    svc="${2:-}"; shift 2 2>/dev/null || usage
    case "$svc" in api|worker|caddy|postgres) ;; *) usage ;; esac
    parse_opts "$@"; only_opts journal "--grep --max"
    if [ -n "$max" ]; then remote journal "$svc" "$since" "$(pattern_slot)" "$max"
    else remote journal "$svc" "$since" "$(encoded_pattern)"; fi
    ;;
  # The slowest statements from pg_stat_statements (needs the server's ravencia-ro to be reinstalled after 16 Nov 2026).
  top-queries)
    limit="${2:-20}"
    { [ $# -le 2 ] && [[ "$limit" =~ ^[0-9]{1,3}$ ]]; } || usage
    remote top-queries "$limit"
    ;;
  *) usage ;;
esac
