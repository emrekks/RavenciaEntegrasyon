#!/usr/bin/env bash
# One command before a ship: runs the checks of Validate that the files changed against the merge base with origin/main are most
# likely to break, side by side, one line per check, and the end of the output of each that failed. Exit 1 when one failed.
#   bash .claude/scripts/ready.sh            run them
#   bash .claude/scripts/ready.sh --plan     only say what would run, why, and what is left to Validate
# Options: --all runs also what does not fit the time budget; --budget <minutes> (default 5); --browser adds the browser checks
# outside a cloud session; --base <rev> another base than the merge base; --plan --json prints the plan as JSON; --as cloud|local and
# --cores <n> plan for another machine. The rules: .claude/scripts/ready-rules.mjs. It never says that the whole suite passed: its
# last line names what only the release's Validate runs.
set -uo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
# A cloud session's variables (Node 24, .NET, the PostgreSQL connection), when the caller did not source them.
session="${HOME:-/root}/.cache/ravencia-cloud/session-env.sh"
if [[ "${CLAUDE_CODE_REMOTE:-}" == true && -z "${MARKETPLACEHUB_TEST_CONNECTION:-}" && -f "$session" ]]; then
  # shellcheck disable=SC1090 # written by cloud-session-start.sh
  source "$session"
fi
command -v node >/dev/null 2>&1 || { echo "ready: node not found" >&2; exit 2; }
if command -v cygpath >/dev/null 2>&1; then here="$(cygpath -m "$here")"; fi
exec node "$here/ready.mjs" "$@"
