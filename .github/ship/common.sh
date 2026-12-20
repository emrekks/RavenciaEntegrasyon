#!/usr/bin/env bash
# Sourced by the Ship workflow's scripts (.github/ship/*.sh). The result lines are ship.sh's (.claude/skills/ship/SKILL.md):
# each goes to the job log and, in a workflow, to the run's summary page too.
# The repository is public: its Actions logs and summaries are public. These scripts print states, shas, counts, branch
# names and error categories only, never a log line or a row of the live server (live-check.sh).

# owner/repo of the GitHub API calls: GH_REPO, else the workflow's GITHUB_REPOSITORY.
ship_repo() { printf '%s' "${GH_REPO:-${GITHUB_REPOSITORY:?GH_REPO or GITHUB_REPOSITORY}}"; }

say() {
  printf '%s\n' "$*"
  # The backticks are Markdown for the summary page.
  # shellcheck disable=SC2016
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then printf -- '- `%s`\n' "$*" >> "$GITHUB_STEP_SUMMARY"; fi
}

# A step output for the workflow (key=value in $GITHUB_OUTPUT); outside a workflow nowhere.
out_kv() { printf '%s=%s\n' "$1" "$2" >> "${GITHUB_OUTPUT:-/dev/null}"; }

# A codex topic as ship.sh takes it (a codex/ prefix is dropped): letters, digits, ".", "_", "-" and "/" only, so it is safe in
# a ref, a jq string and a log line.
valid_topic() { [[ "$1" =~ ^[A-Za-z0-9][A-Za-z0-9._/-]{0,99}$ && "$1" != *..* && "$1" != */ && "$1" != *//* ]]; }
valid_sha() { [[ "$1" =~ ^[0-9a-f]{40}$ ]]; }

# gh api with an answer that parsed: prints the JSON body on success. A failure (network, rate limit, 5xx) is retried a few
# times; a 404 is returned at once as status 4 so callers can tell "gone" from "no answer" (status 1).
ship_api() {
  local out err status attempt
  for attempt in 1 2 3; do
    err="$(mktemp)"
    out="$(gh api "$@" 2>"$err")" && { rm -f "$err"; printf '%s' "$out"; return 0; }
    status=$?
    if grep -q 'HTTP 404' "$err" 2>/dev/null; then rm -f "$err"; return 4; fi
    rm -f "$err"
    ((attempt < 3)) && sleep "${SHIP_API_RETRY_SECONDS:-5}"
  done
  return "${status:-1}"
}
