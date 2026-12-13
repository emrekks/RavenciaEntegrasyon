#!/usr/bin/env bash
# CI gate over move-purity.sh: every commit in <base>..<head> whose subject says it is a move is a claimed pure move and is
# checked with move-purity.sh --allow-using --allow-decl --allow-partial; one impure commit fails the gate (exit 1). A subject
# says it is a move when it matches MOVE_SUBJECT below:
#   "refactor: ..." / "refactor(scope): ..."   the conventional refactor prefix
#   "K7: move ...", "I-e: move ..."           a plan slice id followed by "move"
#   "Move ..."                                 a plain move title
#   "... (pure move)" anywhere                 an explicit purity claim
# Other commits are not looked at: a change that moves code AND rewires it (a new constructor, a wrapped line, a call through a
# new class) is not a pure move and must be titled as what it is ("Break ...", "Re-home ...", "Extract ... and wire it").
# A matching commit that changes no C# file has nothing to compare and passes.
#   bash .claude/scripts/move-purity-gate.sh <base> <head>
# An empty or all-zero <base> (a new branch's first push) or one that is not in the clone falls back to origin/main.
set -Eeuo pipefail

MOVE_SUBJECT='^(refactor(\([^)]*\))?:|[A-Z][0-9a-z-]*: move |Move )|\(pure move\)'

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
base="${1:-}"
head="${2:-HEAD}"
if [[ -z "$base" || "$base" =~ ^0+$ ]] || ! git cat-file -e "$base^{commit}" 2> /dev/null; then
  base="$(git merge-base origin/main "$head" 2> /dev/null)" || { echo "move-purity-gate: no usable base revision." >&2; exit 2; }
fi

# Off main, only commits new relative to origin/main count: a reused codex/<topic> branch that fast-forwards from an old tip must not
# bring commits that main already holds (older, impure move commits) into the range. PURITY_SKIP_MAIN=1 (set by Validate for
# every ref but main) turns this on; for a push to main the range stays before..sha.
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
    *) echo "::error::commit $commit is titled as a move but is not a pure move (see the differences above); if it also rewires code, retitle it (\"Break ...\", \"Re-home ...\") instead of calling it a move." >&2; failed=$((failed + 1)) ;;
  esac
done < <(git rev-list --no-merges --reverse "$head" "^$base" ${exclude[@]+"${exclude[@]}"})

echo "move-purity-gate: $checked move commit(s) checked, $failed impure."
((failed == 0))
