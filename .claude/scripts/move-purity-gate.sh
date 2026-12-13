#!/usr/bin/env bash
# CI gate over move-purity.sh: every commit in <base>..<head> whose subject starts with "refactor:" (or "refactor(scope):") is a
# claimed pure move and is checked with move-purity.sh --allow-using --allow-decl --allow-partial; one impure commit fails the
# gate (exit 1). Other commits are not looked at. A refactor commit that changes no C# file has nothing to compare and passes.
#   bash .claude/scripts/move-purity-gate.sh <base> <head>
# An empty or all-zero <base> (a new branch's first push) or one that is not in the clone falls back to origin/main.
set -Eeuo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
base="${1:-}"
head="${2:-HEAD}"
if [[ -z "$base" || "$base" =~ ^0+$ ]] || ! git cat-file -e "$base^{commit}" 2> /dev/null; then
  base="$(git merge-base origin/main "$head" 2> /dev/null)" || { echo "move-purity-gate: no usable base revision." >&2; exit 2; }
fi

# Off main, only commits new relative to origin/main count: a reused codex/<topic> branch that fast-forwards from an old tip must not
# bring commits that main already holds (older, impure refactor: commits) into the range. PURITY_SKIP_MAIN=1 (set by Validate for
# every ref but main) turns this on; for a push to main the range stays before..sha.
exclude=()
if [[ "${PURITY_SKIP_MAIN:-}" == 1 ]] && git rev-parse --verify --quiet "origin/main^{commit}" > /dev/null; then exclude=("^origin/main"); fi
checked=0 failed=0
while IFS= read -r commit; do
  [[ -n "$commit" ]] || continue
  subject="$(git log -1 --format=%s "$commit")"
  [[ "$subject" =~ ^refactor(\([^\)]*\))?: ]] || continue
  checked=$((checked + 1))
  echo "move-purity-gate: checking $commit $subject"
  code=0
  bash "$here/move-purity.sh" --allow-using --allow-decl --allow-partial "$commit" || code=$?
  case "$code" in
    0) ;;
    2) echo "move-purity-gate: $commit changes no C# file; nothing to compare." ;;
    *) echo "::error::refactor commit $commit is not a pure move (see the differences above); rename its subject if it is not a move." >&2; failed=$((failed + 1)) ;;
  esac
done < <(git rev-list --no-merges --reverse "$head" "^$base" ${exclude[@]+"${exclude[@]}"})

echo "move-purity-gate: $checked refactor commit(s) checked, $failed impure."
((failed == 0))
