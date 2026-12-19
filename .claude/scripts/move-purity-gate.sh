#!/usr/bin/env bash
# CI gate over move-purity.sh: every commit in the range whose subject explicitly claims a pure move is checked with
# move-purity.sh --allow-using --allow-decl --allow-partial; one impure commit fails the gate (exit 1). A subject claims it when
# it matches MOVE_SUBJECT below:
#   "refactor: ..." / "refactor(scope): ..."   the conventional refactor prefix, at the start of the subject
#   "... (pure move)" anywhere                 an explicit purity claim
# Nothing else is a claim: a title that merely uses the word ("Move the K-3 reset to the writers", "K7: move ...", "Move ...
# review dates") is not looked at (19 Dec 2026; two of four failures in a week were the word used in its plain sense). A change
# that moves code AND rewires it (a new constructor, a wrapped line, a call through a new class) is not a pure move and must not
# carry either marker. A matching commit that changes no C# file has nothing to compare and passes.
#   bash .claude/scripts/move-purity-gate.sh <base> <head>
# The range: off main (PURITY_SKIP_MAIN=1, set by Validate for every ref but main) it is always <merge base with origin/main>..
# <head>, the very commits a push of this branch to main will check, however often the branch was pushed. (It used to be the
# push's own before..sha, so a commit of an earlier push of the branch was never checked there and failed main instead, whose
# Validate then did not trigger Deploy: run 50473705340.) On main it is <base>..<head>, the push's own range. An empty or
# all-zero <base> (a new branch's first push) or one that is not in the clone falls back to the merge base with origin/main.
set -Eeuo pipefail

MOVE_SUBJECT='^refactor(\([^)]*\))?:|\(pure move\)'

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
base="${1:-}"
head="${2:-HEAD}"
if [[ "${PURITY_SKIP_MAIN:-}" == 1 ]] && merge_base="$(git merge-base origin/main "$head" 2> /dev/null)"; then
  base="$merge_base"
elif [[ -z "$base" || "$base" =~ ^0+$ ]] || ! git cat-file -e "$base^{commit}" 2> /dev/null; then
  base="$(git merge-base origin/main "$head" 2> /dev/null)" || { echo "move-purity-gate: no usable base revision." >&2; exit 2; }
fi

# Off main, only commits new relative to origin/main count: a reused codex/<topic> branch that fast-forwards from an old tip must not
# bring commits that main already holds into the range.
exclude=()
if [[ "${PURITY_SKIP_MAIN:-}" == 1 ]] && git rev-parse --verify --quiet "origin/main^{commit}" > /dev/null; then exclude=("^origin/main"); fi
checked=0 failed=0
while IFS= read -r commit; do
  [[ -n "$commit" ]] || continue
  subject="$(git log -1 --format=%s "$commit")"
  [[ "$subject" =~ $MOVE_SUBJECT ]] || continue
  checked=$((checked + 1))
  echo "move-purity-gate: checking $commit $subject"
  code=0
  bash "$here/move-purity.sh" --allow-using --allow-decl --allow-partial "$commit" || code=$?
  case "$code" in
    0) ;;
    2) echo "move-purity-gate: $commit changes no C# file; nothing to compare." ;;
    *) echo "::error::commit $commit claims a pure move (\"refactor:\" or \"(pure move)\") but is not one (see the differences above); if it also rewires code, retitle it (\"Break ...\", \"Re-home ...\") without the claim." >&2; failed=$((failed + 1)) ;;
  esac
done < <(git rev-list --no-merges --reverse "$head" "^$base" ${exclude[@]+"${exclude[@]}"})

echo "move-purity-gate: $checked move commit(s) checked, $failed impure."
((failed == 0))
