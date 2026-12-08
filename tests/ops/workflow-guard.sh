#!/usr/bin/env bash
# GitHub Actions supply-chain and script-injection rules (audit SEC-008), run by Validate's ops job:
#   bash tests/ops/workflow-guard.sh [<directory with workflows>]
#   - every `uses:` names a full 40-hex commit SHA (owner/repo[/path]@<sha>), a local action (./...) or a Docker image
#     by digest (docker://...@sha256:<64 hex>); a tag or branch (@v4, @main) fails;
#   - no `run:` script interpolates ${{ github.event.* }} or ${{ github.head_ref }}: the shell would execute text an
#     outsider controls (a branch name, a pull request title). Pass it through `env:` and quote "$VAR" instead;
#   - every workflow sets a top-level `permissions:` block (least privilege; jobs widen it where they need to).
# Default directory: .github/workflows of this repository. Exit 1 lists every violation as file:line.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
workflows="${1:-$tests_dir/../../.github/workflows}"

shopt -s nullglob
files=("$workflows"/*.yml "$workflows"/*.yaml)
((${#files[@]})) || { echo "workflow-guard: no workflow files in $workflows" >&2; exit 1; }

violations=0
for file in "${files[@]}"; do
  # The awk program is single-quoted on purpose: its $-fields belong to awk.
  # shellcheck disable=SC2016
  output="$(awk -v file="${file##*/}" '
    function indent(line) { match(line, /^ */); return RLENGTH }
    function report(line_number, message) { printf "%s:%d: %s\n", file, line_number, message; bad = 1 }
    function check_script(text, line_number) {
      if (text ~ /\$\{\{[^}]*(github\.event\.|github\.head_ref)/)
        report(line_number, "run: interpolates untrusted input (${{ github.event.* }} / github.head_ref); pass it through env:")
    }
    BEGIN { in_run = 0; top_permissions = 0 }
    {
      line = $0
      sub(/\r$/, "", line)
      if (in_run) {
        if (line ~ /^[ \t]*$/ || indent(line) > run_indent) { check_script(line, NR); next }
        in_run = 0
      }
      if (line ~ /^permissions:/) top_permissions = 1
      if (line ~ /^[ \t]*(- )?uses:[ \t]*/) {
        value = line
        sub(/^[ \t]*(- )?uses:[ \t]*/, "", value)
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
      if (line ~ /^[ \t]*(- )?run:/) {
        key = line
        sub(/run:.*/, "", key)
        run_indent = length(key)
        script = line
        sub(/^[ \t]*(- )?run:[ \t]*/, "", script)
        if (script ~ /^[|>][-+0-9]*[ \t]*(#.*)?$/) in_run = 1
        else check_script(script, NR)
      }
    }
    END {
      if (!top_permissions) report(1, "no top-level permissions: block (set read-only defaults, widen per job)")
      exit bad
    }
  ' "$file")" || { printf '%s\n' "$output"; violations=$((violations + 1)); }
done

if ((violations)); then
  echo "workflow-guard: $violations workflow file(s) break the pinning, injection or permissions rules (tests/ops/workflow-guard.sh)." >&2
  exit 1
fi
echo "workflow-guard: ${#files[@]} workflow file(s) pinned, injection-free and with top-level permissions."
