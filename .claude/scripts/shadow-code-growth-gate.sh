#!/usr/bin/env bash
# CI gate: measurement ("shadow") code may not grow. The families and their files are the table of
# tests/MarketplaceHub.Application.Tests/ArchitectureTests/ShadowCodeRegistryArchitectureTests.cs at <head>; each family's source
# lines at <head> are compared with the same files' lines at <base>, counted the same way on both sides (File.ReadAllLines: a
# final line without a newline counts, a final newline adds none). Falling or holding passes, and so does a family that is new
# at <head> (absent from the table at <base>, its files absent too): entering the table with a purpose, an exit and a review
# date is the reviewed step. A family that grew needs a line in a commit message of the range, `Shadow-code-growth: <id> <why>`,
# so a deliberate rise is reasoned where it is reviewed. No number is written by hand, so two branches that touch the table never
# conflict over a line ceiling (until 20 Dec 2026 each family kept a MaxLines constant in the table).
# A family in the table at <base> and not at <head> left it (its exit, as the offer write families on 20 Dec 2026): its files are
# shown with their lines at both ends. Files gone, or still watched by a family at <head> (a rename), pass; files still there that
# no family watches any more are measurement code out of the gate's sight, so they need the same reason line (a family that
# graduates into permanent code says so there).
# Exit 0: nothing grew or every growth is explained; 1: an unexplained growth or unwatched leftover; 2: usage or an unreadable table.
#   bash .claude/scripts/shadow-code-growth-gate.sh <base> <head>
# An empty or all-zero <base> (a new branch's first push) or one that is not in the clone falls back to the merge base with
# origin/main; SHADOW_GATE_OFF_MAIN=1 (Validate sets it for every ref but main) always compares with that merge base, so a branch
# is judged against main however many times it was pushed.
set -Eeuo pipefail

registry="tests/MarketplaceHub.Application.Tests/ArchitectureTests/ShadowCodeRegistryArchitectureTests.cs"
base="${1:-}"
head="${2:-HEAD}"
if [[ "${SHADOW_GATE_OFF_MAIN:-}" == 1 || -z "$base" || "$base" =~ ^0+$ ]] || ! git cat-file -e "$base^{commit}" 2> /dev/null; then
  base="$(git merge-base origin/main "$head" 2> /dev/null)" || { echo "shadow-code-growth-gate: no usable base revision." >&2; exit 2; }
fi

# The families of a table on stdin, one "<id> <file pattern>" line per pattern. A family is `new("<id>",` alone on its line, and
# its files are the next line: `[Persistence + "A.cs", "src/B.cs"],`. A family whose files cannot be read fails the gate (2):
# a table the gate cannot read must not pass as "nothing grew".
families() {
  local line id="" persistence="" item list
  local -a items
  while IFS= read -r line; do
    line="${line%$'\r'}"
    if [[ -n "$id" ]]; then
      [[ "$line" =~ ^[[:space:]]*\[(.+)\],[[:space:]]*$ ]] || { echo "shadow-code-growth-gate: the files of family $id are not one [ ... ], line: $line" >&2; return 2; }
      list="${BASH_REMATCH[1]}"
      IFS=',' read -r -a items <<< "$list"
      for item in "${items[@]}"; do
        if [[ "$item" =~ ^[[:space:]]*Persistence[[:space:]]*\+[[:space:]]*\"([^\"]+)\"[[:space:]]*$ && -n "$persistence" ]]; then
          echo "$id $persistence${BASH_REMATCH[1]}"
        elif [[ "$item" =~ ^[[:space:]]*\"([^\"]+)\"[[:space:]]*$ ]]; then
          echo "$id ${BASH_REMATCH[1]}"
        else
          echo "shadow-code-growth-gate: family $id has a file the gate cannot read: $item" >&2
          return 2
        fi
      done
      id=""
    elif [[ "$line" =~ const\ string\ Persistence\ =\ \"([^\"]+)\"\; ]]; then
      persistence="${BASH_REMATCH[1]}"
    elif [[ "$line" =~ ^[[:space:]]+new\(\"([a-z0-9-]+)\",[[:space:]]*$ ]]; then
      id="${BASH_REMATCH[1]}"
    fi
  done
  [[ -z "$id" ]] || { echo "shadow-code-growth-gate: family $id has no files line" >&2; return 2; }
}

# The files of <rev> a pattern names ("*" stands for part of a file name, as in the test's Matches).
files_at() {
  local rev="$1" pattern="$2" regex
  regex="^$(sed -e 's/[.[\^$+?(){}|]/\\&/g' -e 's/\*/[^\/]*/g' <<< "$pattern")\$"
  git ls-tree -r --name-only "$rev" -- "${pattern%/*}/" | grep -E "$regex" || true
}

# The source lines at <rev> of a family's patterns, as the table in $3 (default: the one at <head>) gives them; with $4 set, only
# the files that no family at <head> watches.
lines_at() {
  local rev="$1" id="$2" table="${3:-$head_families}" unwatched="${4:-}" pattern file total=0 count
  while read -r _ pattern; do
    while IFS= read -r file; do
      [[ -n "$file" ]] || continue
      [[ -z "$unwatched" ]] || ! grep -qxF "$file" <<< "$watched" || continue
      count="$(git show "$rev:$file" | awk 'END { print NR }')"
      total=$((total + count))
    done < <(files_at "$rev" "$pattern")
  done < <(grep -E "^$id " <<< "$table")
  echo "$total"
}

head_families="$(git show "$head:$registry" | families)" || exit 2
[[ -n "$head_families" ]] || { echo "shadow-code-growth-gate: no family found in $registry at $head." >&2; exit 2; }
base_families=""
if git cat-file -e "$base:$registry" 2> /dev/null; then
  base_families="$(git show "$base:$registry" | families)" || exit 2
fi
base_ids="$(cut -d' ' -f1 <<< "$base_families" | sort -u)"
head_ids="$(cut -d' ' -f1 <<< "$head_families" | sort -u)"
# Every file a family at <head> watches.
watched="$(while read -r _ pattern; do files_at "$head" "$pattern"; done <<< "$head_families" | sort -u)"
reasons="$(git log --format=%B "$base..$head" | sed -nE 's/^Shadow-code-growth:[[:space:]]+([a-z0-9-]+)[[:space:]]+([^[:space:]].*)$/\1/p' | sort -u)"

echo "shadow-code-growth-gate: comparing the measurement families at $(git rev-parse --short "$base") and $(git rev-parse --short "$head")"
grew=0
unexplained=()
while IFS= read -r id; do
  now="$(lines_at "$head" "$id")"
  before="$(lines_at "$base" "$id")"
  if (( now <= before )); then
    echo "  $id: $before -> $now lines"
  elif (( before == 0 )) && ! grep -qxF "$id" <<< "$base_ids"; then
    echo "  $id: new family, $now lines"
  else
    grew=$((grew + 1))
    if grep -qxF "$id" <<< "$reasons"; then
      echo "  $id: $before -> $now lines (+$((now - before))), explained by a Shadow-code-growth line"
    else
      echo "  $id: $before -> $now lines (+$((now - before))), no reason"
      unexplained+=("$id")
    fi
  fi
done < <(cut -d' ' -f1 <<< "$head_families" | awk '!seen[$0]++')

# The families that left the table: their files at <base>, counted at both ends from the <base> table's patterns.
while IFS= read -r id; do
  if [[ -z "$id" ]] || grep -qxF "$id" <<< "$head_ids"; then continue; fi
  before="$(lines_at "$base" "$id" "$base_families")"
  left="$(lines_at "$head" "$id" "$base_families" unwatched)"
  if (( left == 0 )); then
    echo "  $id: left the table, $before lines at the base, none left where no family watches them"
  elif grep -qxF "$id" <<< "$reasons"; then
    echo "  $id: left the table, $left of its lines stay where no family watches them, explained by a Shadow-code-growth line"
  else
    echo "  $id: left the table, $left of its lines stay where no family watches them, no reason"
    unexplained+=("$id")
  fi
done < <(cut -d' ' -f1 <<< "$base_families" | awk 'NF && !seen[$0]++')

echo "shadow-code-growth-gate: $grew family(ies) grew, ${#unexplained[@]} without a reason."
if ((${#unexplained[@]})); then
  echo "::error::Measurement code may not grow over its lines at $(git rev-parse --short "$base"): ${unexplained[*]}. Shrink it, move the" \
    "lasting part out of the family (and out of the table's files), or give the reason in a commit message of this push, one line per family:" \
    "Shadow-code-growth: ${unexplained[0]} <why the measurement needs these lines>" >&2
  exit 1
fi
