#!/usr/bin/env bash
# tests/ops/workflow-guard.sh (audit SEC-008): unpinned actions, untrusted input in run: scripts and a missing
# top-level permissions block fail; this repository's workflows pass.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
guard="$tests_dir/workflow-guard.sh"
echo "workflow guard"

status=0
output="$(bash "$guard" 2>&1)" || status=$?
assert_eq "0" "$status" "the repository's workflows pass ($output)"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
check() { # $1 = workflow text; prints the guard's status and output
  rm -rf -- "$work/wf"; mkdir -p "$work/wf"
  printf '%s\n' "$1" > "$work/wf/test.yml"
  local result=0
  guard_output="$(bash "$guard" "$work/wf" 2>&1)" || result=$?
  guard_status="$result"
}

# shellcheck disable=SC2016
good='name: Good
on: push
permissions:
  contents: read
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
      - uses: ./.github/actions/local
      - uses: "docker://alpine@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
      - name: Safe
        env:
          HEAD: ${{ github.head_ref }}
          TITLE: ${{ github.event.pull_request.title }}
        run: |
          echo "$HEAD $TITLE ${{ github.sha }} ${{ github.event_name }}"
      - run: echo "${{ github.ref }}"
        env:
          X: ${{ github.event.issue.title }}'
check "$good"
assert_eq "0" "$guard_status" "pinned actions, env-passed input and top-level permissions pass ($guard_output)"

check "${good/actions\/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1/actions/checkout@v4}"
assert_eq "1" "$guard_status" "a tag-pinned action fails"
assert_contains "$guard_output" "test.yml:9: uses: actions/checkout@v4 is not pinned" "the line is named"

check "${good/actions\/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1/actions/checkout@3d3c42e5}"
assert_eq "1" "$guard_status" "a short SHA fails"

check "${good/actions\/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1/actions/checkout}"
assert_eq "1" "$guard_status" "an action without a ref fails"

check "${good/@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef/:latest}"
assert_eq "1" "$guard_status" "a Docker image by tag fails"

# shellcheck disable=SC2016
check "${good/\$\{\{ github.sha \}\}/\$\{\{ github.event.pull_request.title \}\}}"
assert_eq "1" "$guard_status" "github.event.* inside a block run: fails"
assert_contains "$guard_output" "test.yml:17: run: interpolates untrusted input" "the script line is named"

# shellcheck disable=SC2016
check "${good/echo \"\$\{\{ github.ref \}\}\"/echo \"\$\{\{ github.head_ref \}\}\"}"
assert_eq "1" "$guard_status" "github.head_ref in a one-line run: fails"

check "${good/permissions:
  contents: read
/}"
assert_eq "1" "$guard_status" "a workflow without top-level permissions fails"
assert_contains "$guard_output" "no top-level permissions" "and says so"

finish "workflow guard"
