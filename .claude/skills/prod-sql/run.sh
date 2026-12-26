#!/usr/bin/env bash
# Read-only SQL on the live database. The server's ravencia-ro command wraps the statements in
# BEGIN READ ONLY ... ROLLBACK on a session opened with default_transaction_read_only=on, and refuses
# anything but SELECT / WITH / VALUES / TABLE / EXPLAIN / SHOW, so nothing can be written even by mistake.
# Usage: run.sh [-x] --columns schema.table | run.sh -c "SQL" | run.sh file.sql
# -x prints expanded rows (one column per line). The text may hold no backslash (no psql command) and no backquote.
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

request="sql"
if [ "${1:-}" = "-x" ]; then request="sql -x"; shift; fi

case "${1:-}" in
  --columns)
    table="${2:?schema.table}"
    schema="${table%%.*}"; name="${table#*.}"
    sql="SELECT column_name, data_type, is_nullable FROM information_schema.columns WHERE table_schema = '${schema//\'/}' AND table_name = '${name//\'/}' ORDER BY ordinal_position;"
    ;;
  -c) sql="${2:?SQL}" ;;
  "") echo "usage: run.sh [-x] --columns schema.table | -c \"SQL\" | file.sql" >&2; exit 2 ;;
  *) sql="$(cat "$1")" || exit 2 ;;
esac

printf '%s\n' "$sql" | "${sshx[@]}" "$host" "ravencia-ro $request"
