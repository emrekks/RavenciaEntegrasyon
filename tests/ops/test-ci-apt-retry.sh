#!/usr/bin/env bash
# The "Install age" step of .github/workflows/ci.yml: apt-get update + install are tried up to 5 times with growing waits
# (10, 20, 40, 60 s); the last failure keeps its real exit status. The step's script is cut out of the workflow and run
# against a fake sudo/apt-get/age/sleep: nothing touches the machine.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
workflow="$repository_root/.github/workflows/ci.yml"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin"

echo "ci apt retry"

awk '
  function indent(line) { match(line, /^ */); return RLENGTH }
  /^      - name: Install age[ \t]*$/ { in_step = 1; next }
  in_step && !in_run && /^        run: \|[ \t]*$/ { in_run = 1; next }
  in_run {
    if ($0 ~ /^[ \t]*$/) { print ""; next }
    if (indent($0) <= 8) exit
    print substr($0, 11)
  }
' "$workflow" > "$work/step.sh"
if [[ -s "$work/step.sh" ]]; then pass "the Install age script was found in the workflow"; else fail "the Install age script was found in the workflow"; fi

# apt-get "update" call N plays line N of $STUB_PLAN (an exit status); the last line repeats.
cat > "$work/bin/sudo" <<'STUB'
#!/usr/bin/env bash
[[ "$1" != "-E" ]] || shift
exec "$@"
STUB
cat > "$work/bin/apt-get" <<'STUB'
#!/usr/bin/env bash
for argument in "$@"; do
  if [[ "$argument" == update ]]; then
    count=$(( $(cat "$STUB_DIR/count" 2>/dev/null || echo 0) + 1 ))
    printf '%s' "$count" > "$STUB_DIR/count"
    status="$(sed -n "${count}p" "$STUB_PLAN")"
    [[ -n "$status" ]] || status="$(tail -n 1 "$STUB_PLAN")"
    if [[ "$status" -ne 0 ]]; then echo "E: Failed to fetch (stub)" >&2; fi
    exit "$status"
  fi
done
exit 0
STUB
printf '#!/usr/bin/env bash\necho "age stub"\n' > "$work/bin/age"
cat > "$work/bin/sleep" <<'STUB'
#!/usr/bin/env bash
printf '%s\n' "$1" >> "$STUB_DIR/sleeps"
STUB
chmod +x "$work/bin/"*

run_step() {
  rm -f "$work/count" "$work/sleeps"
  printf '%s\n' "$@" > "$work/plan"
  status=0
  output="$(PATH="$work/bin:$PATH" STUB_DIR="$work" STUB_PLAN="$work/plan" bash "$work/step.sh" 2>&1)" || status=$?
  calls="$(cat "$work/count" 2>/dev/null || echo 0)"
  waits=""
  if [[ -f "$work/sleeps" ]]; then waits="$(tr '\n' ' ' < "$work/sleeps")"; fi
  waits="${waits% }"
}

run_step 100 100 0
assert_eq "0" "$status" "the step passes when the third attempt works"
assert_eq "3" "$calls" "and stops trying once it did"
assert_eq "10 20" "$waits" "after two waits"
assert_contains "$output" "age stub" "and then runs age"

run_step 0
assert_eq "1" "$calls" "a working apt is called once"
assert_eq "" "$waits" "without a wait"

run_step 100
assert_eq "100" "$status" "an apt that never works fails with its real exit code"
assert_eq "5" "$calls" "after 5 attempts"
assert_eq "10 20 40 60" "$waits" "with growing waits"
assert_contains "$output" "E: Failed to fetch (stub)" "its output stays visible"
assert_contains "$output" "failed on attempt 5 (exit code 100)" "and the last failure is named"

finish "ci apt retry"
