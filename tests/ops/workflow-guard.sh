#!/usr/bin/env bash
# GitHub Actions supply-chain and script-injection rules (audit SEC-008), run by Validate's ops job:
#   bash tests/ops/workflow-guard.sh [<directory with workflows>]
# It reads the workflows and the composite actions beside them (../actions/**/action.yml):
#   - every `uses:` names a full 40-hex commit SHA (owner/repo[/path]@<sha>), a local action (./...) or a Docker image
#     by digest (docker://...@sha256:<64 hex>); a tag or branch (@v4, @main) fails;
#   - no `run:` script interpolates ${{ github.event.* }} or ${{ github.head_ref }}: the shell would execute text an
#     outsider controls (a branch name, a pull request title). Pass it through `env:` and quote "$VAR" instead. Every
#     spelling GitHub accepts counts: any case and spacing, github['head_ref'], the whole github context
#     (toJSON(github)), an expression inside a function call or over several lines. In a composite action
#     ${{ inputs.* }} counts too: the caller may hand it such text;
#   - every workflow sets a top-level `permissions:` block (least privilege; jobs widen it where they need to).
# Default directory: .github/workflows of this repository. Exit 1 lists every violation as file:line.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
workflows="${1:-$tests_dir/../../.github/workflows}"

shopt -s nullglob globstar
files=("$workflows"/*.yml "$workflows"/*.yaml)
((${#files[@]})) || { echo "workflow-guard: no workflow files in $workflows" >&2; exit 1; }
workflow_count=${#files[@]}
actions="$(dirname -- "$workflows")/actions"
files+=("$actions"/**/action.yml "$actions"/**/action.yaml)

violations=0
for file in "${files[@]}"; do
  action=0 name="${file##*/}"
  [[ "$file" != "$actions"/* ]] || { action=1; name="actions/${file#"$actions"/}"; }
  # The awk program is single-quoted on purpose: its $-fields belong to awk.
  # shellcheck disable=SC2016
  output="$(awk -v file="$name" -v action="$action" '
    function indent(line) { match(line, /^ */); return RLENGTH }
    function report(line_number, message) { printf "%s:%d: %s\n", file, line_number, message; bad = 1 }
    # One whole expression, without its ${{ }}. Case and spaces do not matter to GitHub, and a[\047b\047] is a.b; what is
    # left in quotes is a plain string.
    function check_expression(text, line_number) {
      text = tolower(text)
      gsub(/[ \t]/, "", text)
      while (match(text, /\[\047[a-z0-9_-]+\047\]/))
        text = substr(text, 1, RSTART - 1) "." substr(text, RSTART + 2, RLENGTH - 4) substr(text, RSTART + RLENGTH)
      gsub(/\047[^\047]*\047/, "\047\047", text)
      if (text ~ /(^|[^a-z0-9_.-])github(\.(event|head_ref|\*))?([^a-z0-9_.-]|\.[^a-z0-9_*]|$)/ || text ~ /(^|[^a-z0-9_.-])github\.event\./)
        report(line_number, "run: interpolates untrusted input (${{ github.event.* }} / github.head_ref); pass it through env:")
      else if (action && text ~ /(^|[^a-z0-9_.-])inputs([^a-z0-9_-]|$)/)
        report(line_number, "run: interpolates an input of the action (${{ inputs.* }}), which may be untrusted; pass it through env:")
    }
    # Follows the expressions of a script over its lines; }} inside a quoted string does not end one.
    function check_script(text, line_number,    at, i, c) {
      while (1) {
        if (!in_expression) {
          at = index(text, "${{")
          if (!at) return
          text = substr(text, at + 3)
          in_expression = 1; quoted = 0; expression = ""; expression_line = line_number
        }
        for (i = 1; i <= length(text); i++) {
          c = substr(text, i, 1)
          if (c == "\047") quoted = !quoted
          if (!quoted && substr(text, i, 2) == "}}") break
          expression = expression c
        }
        if (i > length(text)) { expression = expression " "; return }
        text = substr(text, i + 2)
        in_expression = 0
        check_expression(expression, expression_line)
      }
    }
    function end_script() {
      if (in_expression) check_expression(expression, expression_line)
      in_run = 0; in_expression = 0
    }
    BEGIN { in_run = 0; in_expression = 0; top_permissions = 0 }
    {
      line = $0
      sub(/\r$/, "", line)
      if (in_run) {
        if (line ~ /^[ \t]*$/ || indent(line) > run_indent) { check_script(line, NR); next }
        end_script()
      }
      if (line ~ /^permissions:/) top_permissions = 1
      if (line ~ /^[ \t]*(-[ \t]+)?["\047]?uses["\047]?[ \t]*:/) {
        value = line
        sub(/^[ \t]*(-[ \t]+)?["\047]?uses["\047]?[ \t]*:[ \t]*/, "", value)
        sub(/[ \t]+#.*$/, "", value)
        gsub(/"/, "", value)
        gsub("\047", "", value)
        sub(/[ \t]+$/, "", value)
        if (value ~ /^\.\//) next
        # No {n} intervals: mawk, the default awk on Ubuntu, may not know them.
        at = index(value, "@")
        name = at ? substr(value, 1, at - 1) : value
        ref = at ? substr(value, at + 1) : ""
        if (name ~ /^docker:\/\/[^ @]+$/ && ref ~ /^sha256:/ && length(ref) == 71 && substr(ref, 8) !~ /[^0-9a-f]/) next
        if (name ~ /^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.\/-]+$/ && length(ref) == 40 && ref !~ /[^0-9a-f]/) next
        report(NR, "uses: " value " is not pinned to a full commit SHA (or ./local, docker://...@sha256:)")
        next
      }
      # The value goes on over every deeper line, in a block (run: |) as in a plain or quoted scalar.
      if (match(line, /^[ \t]*(-[ \t]+)?["\047]?run["\047]?[ \t]*:/)) {
        script = substr(line, RLENGTH + 1)
        match(line, /^[ \t]*(-[ \t]+)?/)
        run_indent = RLENGTH
        in_run = 1
        check_script(script, NR)
      } else if (line ~ /^[ \t]*(-[ \t]+)?\{(.*[ \t,{])?["\047]?run["\047]?[ \t]*:/) {
        # A step written as { name: ..., run: ... } on one line.
        check_script(line, NR)
        end_script()
      }
    }
    END {
      end_script()
      if (!action && !top_permissions) report(1, "no top-level permissions: block (set read-only defaults, widen per job)")
      exit bad
    }
  ' "$file")" || { printf '%s\n' "$output"; violations=$((violations + 1)); }
done

if ((violations)); then
  echo "workflow-guard: $violations file(s) break the pinning, injection or permissions rules (tests/ops/workflow-guard.sh)." >&2
  exit 1
fi
echo "workflow-guard: $workflow_count workflow file(s) and $((${#files[@]} - workflow_count)) composite action(s) pinned, injection-free and with top-level permissions."
