#!/usr/bin/env bash
# Hooks (.claude/settings.json) that keep the project's private memory, the repository emrekks/ravencia-ozel, read and pushed on
# the owner's computer and in a cloud session (CLAUDE.md "Memory"); a project thread runs no repository hooks:
#   memory-sync.sh start   SessionStart: brings the private clone up to date and prints its DURUM.md; Claude Code gives a
#                          SessionStart hook's plain stdout to the session. Before it, outside a cloud session: a warning when the
#                          rules and hooks of this checkout are older than main's. It only says so, it never moves a checkout.
#   memory-sync.sh push    Stop: commits KARARLAR.md and DURUM.md, only those two, when they changed, and pushes main. With nothing
#                          to do it leaves after a look at the clone, without a network call.
# The clone: $RAVENCIA_OZEL_DIR when set, else ravencia-ozel next to this repository, else .local-docs/ravencia-ozel (gitignored) in
# the main checkout, cloned there once when it is missing (not in a cloud session, whose repositories are chosen for it).
# Best effort: always exit 0. A push that fails says nothing; its commit stays and the next start reports it. Never a force push, a
# new branch or another file, and nothing in a clone of another repository (RAVENCIA_OZEL_TEST_ORIGIN, for
# tests/ops/test-memory-sync.sh only, names one more accepted origin).
set -uo pipefail

mode="${1:-}"
[[ "$mode" == start || "$mode" == push ]] || exit 0
repository=emrekks/ravencia-ozel
memory=(KARARLAR.md DURUM.md)
rules=(:/CLAUDE.md :/.claude/settings.json :/.claude/scripts/memory-sync.sh)
max_lines=150
max_bytes=8000   # Claude Code keeps 10,000 characters of a hook's stdout; the other lines need the rest
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE
# Nobody is there to answer a question about credentials.
export GIT_TERMINAL_PROMPT=0 GCM_INTERACTIVE=never GH_PROMPT_DISABLED=1

run_limited() {
  local seconds="$1"; shift
  if command -v timeout >/dev/null 2>&1; then timeout -k 2 "$seconds" "$@"; else "$@"; fi </dev/null >/dev/null 2>&1
}

root="${CLAUDE_PROJECT_DIR:-}"
[[ -n "$root" ]] || root="$(git rev-parse --show-toplevel 2>/dev/null)"
root="$(cd -- "${root:-.}" 2>/dev/null && pwd -P)" || exit 0

# A session usually runs in a worktree; the main checkout holds the common .git folder.
main_checkout=""
find_main_checkout() {
  local common
  common="$(git -C "$root" rev-parse --path-format=absolute --git-common-dir 2>/dev/null)" || return 1
  [[ "$common" == */.git ]] || return 1
  main_checkout="${common%/.git}"
}

clone=""
local_docs=""
find_clone() {
  if [[ -n "${RAVENCIA_OZEL_DIR:-}" ]]; then
    if [[ -e "$RAVENCIA_OZEL_DIR/.git" ]]; then clone="$RAVENCIA_OZEL_DIR"; fi
    return
  fi
  if [[ -e "${root%/*}/ravencia-ozel/.git" ]]; then clone="${root%/*}/ravencia-ozel"; return; fi
  find_main_checkout || return
  local_docs="$main_checkout/.local-docs"
  if [[ -e "$local_docs/ravencia-ozel/.git" ]]; then clone="$local_docs/ravencia-ozel"; fi
}

is_private_origin() {
  local url push_url
  url="$(git -C "$clone" remote get-url origin 2>/dev/null)" || return 1
  push_url="$(git -C "$clone" remote get-url --push origin 2>/dev/null)" || return 1
  for url in "$url" "$push_url"; do
    [[ "$url" =~ (^|[/:])"$repository"(\.git)?/?$ ]] && continue
    [[ -n "${RAVENCIA_OZEL_TEST_ORIGIN:-}" && "$url" == "$RAVENCIA_OZEL_TEST_ORIGIN" ]] || return 1
  done
}

# One git call: the branch, the commits origin/main does not have, and whether the paths given (all without any) are changed.
branch="" ahead=0 changed=0 unmerged=0
read_state() {
  local line upstream="" status
  branch="" ahead=0 changed=0 unmerged=0
  status="$(git -C "$clone" --no-optional-locks status --porcelain=v2 --branch --untracked-files=no -- "$@" 2>/dev/null)" || return 1
  while IFS= read -r line; do
    case "$line" in
      "# branch.head "*) branch="${line#\# branch.head }" ;;
      "# branch.upstream "*) upstream="${line#\# branch.upstream }" ;;
      "# branch.ab "*) ahead="${line#\# branch.ab +}"; ahead="${ahead%% *}" ;;
      "#"*|"") ;;
      "u "*) unmerged=1; changed=1 ;;
      *) changed=1 ;;
    esac
  done <<<"$status"
  # A branch that does not follow origin/main is counted against it.
  [[ "$upstream" == origin/main ]] || ahead="$(git -C "$clone" rev-list --count origin/main..HEAD 2>/dev/null || echo 0)"
}

# git pull --rebase in two steps, so the time limit falls on the network and never leaves a rebase half done.
pull_rebase() {
  run_limited "$1" git -C "$clone" fetch --quiet origin main || return 1
  git -C "$clone" merge-base --is-ancestor origin/main HEAD 2>/dev/null && return 0
  run_limited 8 git -C "$clone" -c rebase.autoStash=false rebase --quiet origin/main && return 0
  run_limited 5 git -C "$clone" rebase --abort
  return 1
}

push_memory() {
  find_clone
  [[ -n "$clone" ]] || return 0
  read_state "${memory[@]}" || return 0
  ((changed || ahead)) || return 0
  # "(detached)" is also a rebase somebody has not finished.
  [[ -n "$branch" && "$branch" != "(detached)" ]] && ((!unmerged)) || return 0
  is_private_origin || return 0
  if ((changed)); then
    # A deleted or emptied file is an accident, not a decision.
    [[ -s "$clone/KARARLAR.md" && -s "$clone/DURUM.md" ]] || return 0
    run_limited 3 git -C "$clone" add -- "${memory[@]}" || return 0
    run_limited 5 git -C "$clone" commit --quiet -m "Memory: decisions and state" -- "${memory[@]}" || return 0
  fi
  [[ "$branch" == main ]] || return 0
  pull_rebase 8 || return 0
  run_limited 10 git -C "$clone" push --quiet origin main
}

clone_once() {
  [[ -z "${RAVENCIA_OZEL_DIR:-}" && "${CLAUDE_CODE_REMOTE:-}" != true && -n "$local_docs" ]] || return 0
  command -v gh >/dev/null 2>&1 && mkdir -p -- "$local_docs" 2>/dev/null || return 0
  # Beside its place first: a clone that is cut off must not look like the memory.
  local target="$local_docs/ravencia-ozel" part="$local_docs/.ravencia-ozel.$$"
  [[ ! -e "$target" ]] || return 0
  if run_limited 25 gh repo clone "$repository" "$part" -- --quiet && [[ ! -e "$target" ]] && mv -- "$part" "$target" 2>/dev/null; then
    clone="$target"
  else
    rm -rf -- "$part" 2>/dev/null
  fi
}

print_state_file() {
  local LC_ALL=C line shown=0 bytes=0 total   # C: a length is in bytes, never fewer than the characters
  total="$(awk 'END { print NR }' "$clone/DURUM.md")"
  while IFS= read -r line || [[ -n "$line" ]]; do
    line="${line%$'\r'}"
    bytes=$((bytes + ${#line} + 1))
    ((shown < max_lines && bytes <= max_bytes)) || break
    printf '%s\n' "$line"
    shown=$((shown + 1))
  done <"$clone/DURUM.md"
  if ((shown < total)); then echo "(DURUM.md is cut here: $shown of $total lines shown; read the rest in $place/DURUM.md)"; fi
}

# The fetch of this public repository runs beside the private pull; its result is waited for just before the first line is printed.
rules_fetch=""
fetch_rules() {
  [[ "${CLAUDE_CODE_REMOTE:-}" != true ]] || return 0   # a cloud session's clone is fresh
  run_limited 8 git -C "$root" fetch --quiet --no-auto-maintenance --no-write-fetch-head origin main &
  rules_fetch=$!
}
print_rules_warning() {
  local behind differs=0
  [[ -n "$rules_fetch" ]] && wait "$rules_fetch" || return 0
  # A branch with commits of its own is not told: the difference can be its own edit.
  git -C "$root" merge-base --is-ancestor HEAD origin/main || return 0
  git -C "$root" diff --quiet HEAD origin/main -- "${rules[@]}" || differs=$?
  ((differs == 1)) || return 0
  behind="$(git -C "$root" rev-list --count HEAD..origin/main)" || return 0
  echo "This checkout is $behind commit(s) behind origin/main and its rules and hooks are older than main's: before working read the current rules with: git show origin/main:CLAUDE.md"
  [[ -n "$main_checkout" ]] || find_main_checkout || return 0
  echo "A session on the owner's PC may bring the main checkout up to date when it is clean and on no branch: git -C \"$(cygpath -m -- "$main_checkout" 2>/dev/null || printf '%s' "$main_checkout")\" checkout --detach origin/main"
}

start_memory() {
  local fresh=0 place pull_note=""
  fetch_rules
  find_clone
  if [[ -z "$clone" ]]; then clone_once; [[ -z "$clone" ]] || fresh=1; fi
  if [[ -z "$clone" ]] || ! is_private_origin || [[ ! -r "$clone/DURUM.md" ]] || ! read_state; then
    print_rules_warning
    echo "Private memory ($repository) could not be read: no usable clone. Try the gh command in CLAUDE.md \"Memory\"; if that fails too, say so in the first answer. What must be connected: CLAUDE.md \"Start of a session\"."
    return 0
  fi
  if ((!fresh)); then
    if [[ "$branch" != main ]]; then pull_note="the clone is on $branch, not main"
    elif ((changed)); then pull_note="the clone has uncommitted changes"
    elif ! pull_rebase 20; then pull_note="git pull --rebase failed"
    fi
    read_state || true
  fi
  # A path the Read tool opens on Windows too.
  place="$(cygpath -m -- "$clone" 2>/dev/null || printf '%s' "$clone")"
  print_rules_warning
  echo "Private memory ($repository), clone: $place"
  if [[ -n "$pull_note" ]]; then echo "Not pulled, so this may be out of date: $pull_note."; fi
  if ((ahead)); then echo "The clone holds $ahead commit(s) that are not pushed to main; on main the end of the next turn tries again, look into it if they stay."; fi
  echo "--- DURUM.md ---"
  print_state_file
  echo "--- end of DURUM.md ---"
  echo "The owner's decisions are in $place/KARARLAR.md: read it before deciding or asking."
  echo "Write a new decision or a changed state into those two files; they are committed and pushed automatically at the end of the turn."
}

if [[ "$mode" == start ]]; then start_memory 2>/dev/null; else push_memory >/dev/null 2>&1; fi
exit 0
