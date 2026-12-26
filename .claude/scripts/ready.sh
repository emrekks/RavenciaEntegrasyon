#!/usr/bin/env bash
# The local test run: from the files changed against the merge base with origin/main it picks the checks of Validate they are most likely
# to break and runs them side by side, one line per check, with the end of the output of each that failed. Exit 1 when one failed.
#   bash .claude/scripts/ready.sh            run them: static checks, then build, unit tests and golden PostgreSQL classes, 5 minutes
#   bash .claude/scripts/ready.sh --ship     the static ones alone, about 10 seconds: what cloud-ship.sh runs before every push
#   bash .claude/scripts/ready.sh --plan     only say what would run, why, and what is left to Validate
# Options: --all runs also what does not fit the time budget; --budget <minutes>; --browser adds the browser checks of the changed screens;
# --base <rev> another base than the merge base; --plan --json prints the plan as JSON; --as cloud|local and --cores <n> plan for
# another machine. A green run is remembered by the files it saw (ready-green.json in the git folder): the same files are not checked
# again, a new commit of them only by the gates that read commits. The rules: .claude/scripts/ready-rules.mjs. It never says that the
# whole suite passed: its last line names what only the release's Validate runs.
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
