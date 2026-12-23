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
actions_in_tree="$(find "$tests_dir/../../.github/actions" -name 'action.y*ml' | wc -l)"
assert_contains "$output" "and $((actions_in_tree)) composite action(s)" "its composite actions are read as well"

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

# Every spelling of the same untrusted value counts.
injection() { # $1 = name, $2 = the step, $3 = the line reported (the step starts at line 9)
  check "name: Bad
on: push
permissions:
  contents: read
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
$2"
  assert_eq "1" "$guard_status" "$1 fails"
  assert_contains "$guard_output" "test.yml:$3: run: interpolates untrusted input" "$1 is named"
}
harmless() { # $1 = name, $2 = the step
  check "name: Fine
on: push
permissions:
  contents: read
jobs:
  build:
    runs-on: ubuntu-latest
    steps:
$2"
  assert_eq "0" "$guard_status" "$1 passes ($guard_output)"
}
# shellcheck disable=SC2016 # literal GitHub expressions
{
  injection "an expression without spaces" '      - run: echo "${{github.event.issue.title}}"' 9
  injection "github.head_ref without spaces" '      - run: echo ${{github.head_ref}}' 9
  injection "another case" '      - run: echo "${{ GitHub.Event.issue.title }}"' 9
  injection "an index instead of a dot" "      - run: echo \"\${{ github['head_ref'] }}\"" 9
  injection "an index into the event" "      - run: echo \"\${{ github['event']['issue'].title }}\"" 9
  injection "an index below github.event" "      - run: echo \"\${{ github.event['issue'].title }}\"" 9
  injection "the whole event" '      - run: echo "${{ toJSON(github.event) }}"' 9
  injection "the whole github context" '      - run: echo "${{ toJSON(github) }}"' 9
  injection "a value behind a brace in a string" "      - run: echo \"\${{ format('{0}', github.head_ref) }}\"" 9
  injection "a second expression on the line" '      - run: echo "${{ github.sha }} ${{ github.head_ref }}"' 9
  injection "an expression over several lines" '      - run: |
          echo "${{
            github.head_ref
          }}"' 10
  injection "a plain scalar that goes on" '      - run: echo
          "${{ github.head_ref }}"' 10
  injection "a quoted run key" '      - "run": echo "${{ github.head_ref }}"' 9
  injection "more spaces after the dash" '      -   run: |
            echo "${{ github.head_ref }}"' 10
  injection "a step on one line" '      - { name: Bad, run: "echo ${{ github.head_ref }}" }' 9
  harmless "a safe field, a string and a look-alike name" "      - run: |
          echo \"\${{ github.event_name }} \${{ github['sha'] }} \${{ github.event_name == 'github.event.x' }}\"
          echo \"\${{ steps.github.outputs.head_ref }} github.event.issue.title\"
        env:
          TITLE: \${{ github.event.issue.title }}"
  harmless "an input of a workflow" '      - run: echo "${{ inputs.days }}"'
}

check "${good/uses: actions\/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1/  \"uses\": actions/checkout@v4}"
assert_eq "1" "$guard_status" "a tag behind a quoted uses key fails"

# Composite actions in ../actions: the same run: and uses: rules, inputs.* in a script too, no permissions block.
check_action() { # $1 = the steps; the action lies two folders deep
  rm -rf -- "$work/actions"; mkdir -p "$work/actions/group/demo"
  printf '%s\n' "name: Demo
inputs:
  title:
    required: true
runs:
  using: composite
  steps:
$1" > "$work/actions/group/demo/action.yml"
  check "$good"
}
# shellcheck disable=SC2016 # literal GitHub expressions
{
  check_action '    - shell: bash
      env:
        TITLE: ${{ inputs.title }}
      run: echo "$TITLE" "${{ github.action_path }}"'
  assert_eq "0" "$guard_status" "a composite action that passes its input through env: passes ($guard_output)"
  assert_contains "$guard_output" "1 workflow file(s) and 1 composite action(s)" "and is counted"
  check_action '    - shell: bash
      run: |
        echo "${{ github.event.pull_request.title }}"'
  assert_eq "1" "$guard_status" "github.event.* in a composite action's script fails"
  assert_contains "$guard_output" "actions/group/demo/action.yml:10: run: interpolates untrusted input" "the action's line is named"
  check_action '    - shell: bash
      run: echo "${{ inputs.title }}"'
  assert_eq "1" "$guard_status" "an input in a composite action's script fails"
  assert_contains "$guard_output" "actions/group/demo/action.yml:9: run: interpolates an input" "and says so"
  check_action '    - uses: actions/checkout@v4'
  assert_eq "1" "$guard_status" "a tag-pinned action in a composite action fails"
}

finish "workflow guard"
