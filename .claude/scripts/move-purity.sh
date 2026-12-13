#!/usr/bin/env bash
# Review aid (Validate runs it over "refactor:" commits via move-purity-gate.sh): did a "pure move / split / extract" commit only MOVE C# code?
#   bash .claude/scripts/move-purity.sh [flags] <base-rev> <head-rev> [--path <prefix>]... [--old <file>]... [--new <file>]...
#   bash .claude/scripts/move-purity.sh [flags] <rev>            # same as <rev>^ <rev>
# The C# of the old files (read at base-rev) and of the new files (read at head-rev) is reduced to code lines (comments and
# blank space dropped, runs of blanks folded to one, lines that are only a brace dropped) and compared as MULTISETS of lines:
# every line must exist as often on the other side. Without --old/--new the files are every *.cs that differs between the two
# revisions (--path limits them to a path prefix; a file missing at a revision counts for the other side only).
# Differences you can allow, each by an explicit flag (everything else is a difference):
#   --allow-using     using directives and namespace lines
#   --allow-decl      class / struct / record / interface / enum declaration lines (the wrapper of the moved code)
#   --allow-partial   the word "partial" (a class split across files)
#   --list-braceless  list every unbraced head of the new side (default: only those whose body differs from the old side's)
#   --rename OLD=NEW  a literal text replaced in the OLD side before comparing; may be repeated; OLD ends at the first "="
#                     (e.g. --rename "tenant.TenantId=tenantId" for a lifted local)
# Output: the lines only in the old side and only in the new side (first 40 of each, with file:line), then the braceless-body
# WARNINGS (see below). Exit code: 0 identical under the allowed classes, 1 differences, 2 usage error.
# Scope warning (never changes the exit code): every line of the new side that opens an if / else if / else / for / foreach /
# while WITHOUT braces is read with its body (the next line, or the rest of its own line); a head whose body is not the one the
# same head had in the old side is listed as CHANGED. A line multiset cannot see order, so the scope an unbraced body governs
# is checked here.
# What it cannot see: a line moved into another condition or another place (order and nesting are not compared), a changed
# call target on an unchanged line, behaviour of an edited line that happens to exist elsewhere, text inside a multi-line
# verbatim string, and anything that is not a C# line. It answers "was code only moved", not "is the new call equivalent".
set -Eeuo pipefail

usage() { sed -n '2,/^set -E/p' "$0" | sed '$d' | sed 's/^# \{0,1\}//'; exit 2; }

allow_using=0 allow_decl=0 allow_partial=0 list_braceless=0
renames=() paths=() old_files=() new_files=() revs=()
while (($#)); do
  case "$1" in
    --allow-using) allow_using=1; shift ;;
    --allow-decl) allow_decl=1; shift ;;
    --allow-partial) allow_partial=1; shift ;;
    --list-braceless) list_braceless=1; shift ;;
    --rename) [[ $# -ge 2 && "$2" == *=* ]] || usage; renames+=("$2"); shift 2 ;;
    --path) [[ $# -ge 2 ]] || usage; paths+=("$2"); shift 2 ;;
    --old) [[ $# -ge 2 ]] || usage; old_files+=("$2"); shift 2 ;;
    --new) [[ $# -ge 2 ]] || usage; new_files+=("$2"); shift 2 ;;
    -h|--help) usage ;;
    -*) echo "Unknown option $1" >&2; usage ;;
    *) revs+=("$1"); shift ;;
  esac
done
case ${#revs[@]} in
  1) base="${revs[0]}^"; head="${revs[0]}" ;;
  2) base="${revs[0]}"; head="${revs[1]}" ;;
  *) usage ;;
esac
git rev-parse --verify --quiet "$base^{commit}" > /dev/null || { echo "Unknown revision $base" >&2; exit 2; }
git rev-parse --verify --quiet "$head^{commit}" > /dev/null || { echo "Unknown revision $head" >&2; exit 2; }

exists_at() { git cat-file -e "$1:$2" 2> /dev/null; }
if ((${#old_files[@]} == 0 && ${#new_files[@]} == 0)); then
  changed=()
  while IFS= read -r file; do changed+=("$file"); done < <(git diff --no-renames --name-only "$base" "$head" -- '*.cs')
  for file in "${changed[@]}"; do
    if ((${#paths[@]})); then
      keep=0
      for prefix in "${paths[@]}"; do [[ "$file" == "$prefix"* ]] && keep=1; done
      ((keep)) || continue
    fi
    if exists_at "$base" "$file"; then old_files+=("$file"); fi
    if exists_at "$head" "$file"; then new_files+=("$file"); fi
  done
fi
if ((${#old_files[@]} == 0 && ${#new_files[@]} == 0)); then echo "No C# files to compare." >&2; exit 2; fi

# One awk program turns a C# file into "file:line<TAB>code line" rows: comments dropped (strings and char literals are
# respected), blanks folded and trimmed, empty lines dropped, brace-only lines dropped.
read -r -d '' normalize_awk <<'AWK' || true
BEGIN { inblock = 0; inraw = 0 }
{
  line = $0; out = ""; i = 1; n = length(line)
  while (i <= n) {
    if (inblock) {
      k = index(substr(line, i), "*/")
      if (k == 0) { i = n + 1 } else { i += k + 1; inblock = 0; out = out " " }
      continue
    }
    if (inraw) {
      k = index(substr(line, i), "\"\"\"")
      if (k == 0) { out = out substr(line, i); i = n + 1 } else { out = out substr(line, i, k + 2); i += k + 2; inraw = 0 }
      continue
    }
    c = substr(line, i, 1); d = substr(line, i, 2)
    if (d == "//") break
    if (d == "/*") { inblock = 1; i += 2; continue }
    if (substr(line, i, 3) == "\"\"\"") { inraw = 1; out = out "\"\"\""; i += 3; continue }
    if (c == "\"") {
      verbatim = (out ~ /@$/ || out ~ /@\$$/ || out ~ /\$@$/)
      out = out c; i++
      while (i <= n) {
        e = substr(line, i, 1)
        if (verbatim && e == "\"" && substr(line, i + 1, 1) == "\"") { out = out "\"\""; i += 2; continue }
        if (!verbatim && e == "\\") { out = out substr(line, i, 2); i += 2; continue }
        out = out e; i++
        if (e == "\"") break
      }
      continue
    }
    if (c == "'") {
      out = out c; i++
      while (i <= n) {
        e = substr(line, i, 1)
        if (e == "\\") { out = out substr(line, i, 2); i += 2; continue }
        out = out e; i++
        if (e == "'") break
      }
      continue
    }
    out = out c; i++
  }
  gsub(/[ \t\r]+/, " ", out); sub(/^ /, "", out); sub(/ $/, "", out)
  if (out == "" || out ~ /^[{}];?$/) next
  printf "%s:%d\t%s\n", tag, FNR, out
}
AWK

# One awk program applies the allowed classes and the renames to the rows of a side.
read -r -d '' filter_awk <<'AWK' || true
function repl(s, a, b,   r, k) {
  if (a == "") return s
  r = ""
  while ((k = index(s, a)) > 0) { r = r substr(s, 1, k - 1) b; s = substr(s, k + length(a)) }
  return r s
}
BEGIN {
  FS = "\t"; OFS = "\t"; nren = 0
  while (renamefile != "" && (getline spec < renamefile) > 0) {
    k = index(spec, "=")
    if (k > 1) { ra[nren] = substr(spec, 1, k - 1); rb[nren] = substr(spec, k + 1); nren++ }
  }
}
{
  text = $2
  if (usepartial) { gsub(/ partial /, " ", text); sub(/^partial /, "", text) }
  if (using && text ~ /^(global )?using / && text !~ /^using (var |await |\()/) next
  if (using && text ~ /^namespace /) next
  if (decl && text ~ /^((public|internal|private|protected|static|sealed|abstract|readonly|unsafe|file|new|partial|ref) )*(class|struct|record|interface|enum) /) next
  if (isold == 1) for (j = 0; j < nren; j++) text = repl(text, ra[j], rb[j])
  print $1, text
}
AWK

# Rows of a side: files read at a revision, tagged with the file name, normalised and filtered.
side_rows() { # <rev> <isold 0|1> <file>...
  local rev="$1" isold="$2" file
  shift 2
  for file in "$@"; do
    git show "$rev:$file" | awk -v tag="$file" "$normalize_awk"
  done | awk -v using="$allow_using" -v decl="$allow_decl" -v usepartial="$allow_partial" -v isold="$isold" -v renamefile="$work/renames.txt" "$filter_awk"
}

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
: > "$work/renames.txt"
for rename in "${renames[@]+"${renames[@]}"}"; do printf '%s\n' "$rename" >> "$work/renames.txt"; done
side_rows "$base" 1 "${old_files[@]+"${old_files[@]}"}" > "$work/old.tsv"
side_rows "$head" 0 "${new_files[@]+"${new_files[@]}"}" > "$work/new.tsv"

# Multiset comparison: a line is matched while the other side still has an unmatched copy of the same text.
awk -F'\t' -v limit=40 -v outdir="$work" '
  FILENAME == ARGV[1] { oldn[$2]++; ol[++no] = $1; ot[no] = $2; next }
  { newn[$2]++; nl[++nn] = $1; nt[nn] = $2 }
  END {
    for (t in oldn) { m = oldn[t] < newn[t] ? oldn[t] : newn[t]; keep[t] = m }
    for (i = 1; i <= no; i++) { t = ot[i]; if (usedo[t] < keep[t]) usedo[t]++; else { xo++; if (xo <= limit) printf "  - %s\t%s\n", ol[i], t > outdir "/only-old.txt" } }
    for (i = 1; i <= nn; i++) { t = nt[i]; if (usedn[t] < keep[t]) usedn[t]++; else { xn++; if (xn <= limit) printf "  + %s\t%s\n", nl[i], t > outdir "/only-new.txt" } }
    printf "%d %d %d %d\n", no, nn, xo, xn > outdir "/counts.txt"
  }' "$work/old.tsv" "$work/new.tsv"
touch "$work/only-old.txt" "$work/only-new.txt"
read -r old_count new_count only_old only_new < "$work/counts.txt"

echo "move-purity: ${#old_files[@]} old file(s) at $base, ${#new_files[@]} new file(s) at $head"
echo "code lines compared: old $old_count, new $new_count"
if ((only_old == 0 && only_new == 0)); then
  echo "RESULT: the code lines are the same on both sides (under the allowed classes: using=$allow_using decl=$allow_decl partial=$allow_partial renames=${#renames[@]})."
else
  echo "RESULT: DIFFERENT. Only in the old side: $only_old line(s); only in the new side: $only_new line(s)."
  if ((only_old)); then echo "Only in old (first 40):"; cat "$work/only-old.txt"; fi
  if ((only_new)); then echo "Only in new (first 40):"; cat "$work/only-new.txt"; fi
fi

# Scope warning: unbraced if/else/for/foreach/while heads of a side, with the line that follows each. A condition that runs over
# several lines is read to its closing parenthesis (counting parentheses); a head whose body is on the same line carries it after
# that parenthesis.
read -r -d '' braceless_awk <<'AWK' || true
  function parens(t,   k, c, depth) {
    depth = 0
    for (k = 1; k <= length(t); k++) {
      c = substr(t, k, 1)
      if (c == "(") depth++
      else if (c == ")") { depth--; if (depth == 0) return k }
    }
    return 0
  }
  { loc[NR] = $1; txt[NR] = $2 }
  END {
    for (i = 1; i <= NR; i++) {
      t = txt[i]; head = t
      if (t ~ /^else( |$)/ && t !~ /^else if/) {
        rest = substr(t, 5); sub(/^ /, "", rest); last = i
      } else if (t ~ /^(if|else if|for|foreach|while) ?\(/) {
        last = i; joined = t
        while ((cl = parens(joined)) == 0 && last < NR && last - i < 12) { last++; joined = joined " " txt[last] }
        if (cl == 0) continue
        head = joined
        rest = substr(joined, cl + 1); sub(/^ /, "", rest)
      } else continue
      if (rest ~ /^\{/ || rest == ";") continue
      body = (rest == "") ? ((last < NR) ? txt[last + 1] : "") : rest
      print loc[i] "\t" head "\t" body
    }
  }
AWK
awk -F'\t' "$braceless_awk" "$work/old.tsv" > "$work/old-braceless.tsv"
awk -F'\t' "$braceless_awk" "$work/new.tsv" > "$work/new-braceless.tsv"
# A new-side head is CHANGED when no old head has the same text and the same body (the line after it, or the rest of its line).
awk -F'\t' -v all="$list_braceless" -v limit=40 -v outfile="$work/braceless.txt" -v countfile="$work/braceless-counts.txt" '
  FILENAME == ARGV[1] { seen[$2 "\034" $3]++; next }
  {
    total++
    isnew = (($2 "\034" $3) in seen) ? 0 : 1
    if (isnew) nchanged++
    if ((isnew || all == 1) && ++shown <= limit) printf "  ? %s\t%s  <body> %s%s\n", $1, $2, $3, isnew ? "  CHANGED" : "" > outfile
  }
  END { printf "%d %d\n", total + 0, nchanged + 0 > countfile }' "$work/old-braceless.tsv" "$work/new-braceless.tsv"
touch "$work/braceless.txt"
read -r new_heads changed_heads < "$work/braceless-counts.txt"
if ((new_heads == 0)); then
  echo "Scope: no unbraced if/else/loop body in the new side."
elif ((changed_heads == 0 && list_braceless == 0)); then
  echo "Scope: $new_heads unbraced if/else/loop head(s) in the new side, every one with the same body as in the old side (--list-braceless shows them)."
else
  echo "WARNING (scope, does not change the exit code): $new_heads unbraced if/else/loop head(s) in the new side, $changed_heads with a body that is not the old side's. First 40 listed:"
  cat "$work/braceless.txt"
fi


if ((only_old == 0 && only_new == 0)); then exit 0; fi
exit 1
