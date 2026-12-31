#!/usr/bin/env bash
# .claude/scripts/ci-chromium.sh: Chromium's packages on a CI runner. A slow or broken first mirror costs one short attempt, then the
# mirror is left out; three failures keep the real exit code. sudo, npx, dpkg and chown are stand-ins: nothing touches the machine.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/bin" "$work/scripts"
echo "ci chromium"

cp "$repository_root/.claude/scripts/ci-chromium.sh" "$work/scripts/"
# shellcheck disable=SC2016 # the text of the stand-in
printf '#!/usr/bin/env bash\necho sources >>"$STUB/calls"\nexit "${SOURCES_STATUS:-0}"\n' >"$work/scripts/ci-apt-ubuntu-only.sh"
cat >"$work/bin/sudo" <<'STUB'
#!/usr/bin/env bash
[[ "$1" != "-E" ]] || shift
exec "$@"
STUB
# Call N plays line N of the plan: an exit status, or "slow" for a mirror that never gets done.
cat >"$work/bin/npx" <<'STUB'
#!/usr/bin/env bash
echo "$*" >>"$STUB/calls"
count="$(grep -c '^playwright' "$STUB/calls")"
step="$(sed -n "${count}p" "$STUB/plan")"
[[ "$step" != slow ]] || exec /bin/sleep 30
exit "$step"
STUB
# shellcheck disable=SC2016
printf '#!/usr/bin/env bash\necho dpkg >>"$STUB/calls"\n' >"$work/bin/dpkg"
printf '#!/usr/bin/env bash\nexit 0\n' >"$work/bin/chown"
chmod +x "$work/bin/"*

run() {
  local cached="$1"; shift
  : >"$work/calls"; printf '%s\n' "$@" >"$work/plan"
  printf 'http://azure.archive.ubuntu.com/ubuntu/\tpriority:1\nhttps://archive.ubuntu.com/ubuntu/\tpriority:2\n' >"$work/mirrors"
  status=0
  out="$(PATH="$work/bin:$PATH" STUB="$work" APT_MIRRORS_FILE="$work/mirrors" CHROMIUM_FIRST_SECONDS=1 CHROMIUM_WAIT_SECONDS=0 \
    bash "$work/scripts/ci-chromium.sh" "$cached" 2>&1)" || status=$?
  calls="$(tr '\n' ',' <"$work/calls")"
}

run true 0
assert_eq "0 sources,playwright install-deps chromium," "$status $calls" "the other sources are switched off, then one attempt; a cached browser needs its libraries only"
assert_eq "2" "$(wc -l <"$work/mirrors" | tr -d ' ')" "a good mirror stays in the list"
run false 0
assert_contains "$calls" "playwright install --with-deps chromium," "without the cache the browser is downloaded too"
run true slow 0
assert_eq "0 sources,playwright install-deps chromium,dpkg,playwright install-deps chromium," "$status $calls" "a slow mirror is cut and tried again"
assert_eq "https://archive.ubuntu.com/ubuntu/" "$(cut -f1 "$work/mirrors")" "without that mirror"
assert_contains "$out" "failed on attempt 1 of 3 (exit code 124" "and the run says so"
run true 100 100 100
assert_eq "100" "$status" "three failures keep the real exit code"
assert_eq "3" "$(grep -c '^playwright' "$work/calls")" "after three attempts"
SOURCES_STATUS=7 run true 0
assert_eq "0" "$status" "a failure to switch the other sources off does not stop it"
assert_contains "$out" "::warning::Could not switch off the package sources" "and is a warning on the run"
finish "ci chromium"
