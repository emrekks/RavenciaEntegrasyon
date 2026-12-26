#!/usr/bin/env bash
# Whether the commit of a main push already passed Validate as the tip of one of this repository's own branches (Validate's plan
# job, step "Look up an earlier green run of this commit"):
#   prior-validate.sh <sha>   prints validated=true or validated=false for $GITHUB_OUTPUT; the reason goes to stderr. Always exits 0.
# The queue pushes main as a fast-forward, so main's new tip is the very commit whose Validate the ship waited for. One earlier run
# makes it true only when all of this holds, checked here on every run GitHub lists and not left to the query's filters:
#   - the same commit (head_sha), so the same tree, the same history and the same workflow file: a push runs the ci.yml of the
#     pushed commit, so a change to ci.yml, or a merge commit, is another sha and runs everything;
#   - a push event of this repository (head_repository too) on main or codex/train-*: only those run every check (ci.yml, plan's
#     postgres_needed and design_needed; a push of any other codex/** branch leaves the heavy ones out). A pull request run, which a
#     fork can start and which tests a merge commit, never counts, nor does a manual run;
#   - completed with success: a red, cancelled or still running one never counts.
# No answer from GitHub (three tries) counts as "not validated": everything runs.
# Needs GH_TOKEN (actions: read), GITHUB_REPOSITORY and, in a workflow, GITHUB_RUN_ID (this run never counts for itself).
set -u

sha="${1:-}" repository="${GITHUB_REPOSITORY:-}" own="${GITHUB_RUN_ID:-0}"
answer() { echo "$2" >&2; echo "validated=$1"; exit 0; }
if [[ ! "$sha" =~ ^[0-9a-f]{40}$ || ! "$repository" =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ || ! "$own" =~ ^[0-9]+$ ]]; then
  answer false "No usable commit, repository or run id: everything runs."
fi

filter=".workflow_runs[] | select(.head_sha == \"$sha\" and .event == \"push\" and .status == \"completed\" and .conclusion == \"success\"
  and .path == \".github/workflows/ci.yml\" and .repository.full_name == \"$repository\" and .head_repository.full_name == \"$repository\"
  and ((.head_branch // \"\") | . == \"main\" or startswith(\"codex/train-\")) and .id != $own) | .id"
for attempt in 1 2 3; do
  if ids="$(gh api "repos/$repository/actions/workflows/ci.yml/runs?head_sha=$sha&event=push&status=success&per_page=100" --jq "$filter" 2>/dev/null)"; then
    id="$(head -n 1 <<<"$ids")"
    [[ "$id" =~ ^[0-9]+$ ]] && answer true "Commit $sha already passed Validate in run $id; its checks are not run again."
    answer false "Commit $sha has no earlier green Validate push run: everything runs."
  fi
  ((attempt == 3)) || sleep "${PRIOR_VALIDATE_RETRY_SECONDS:-5}"
done
answer false "GitHub did not answer: everything runs."
