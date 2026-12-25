#!/usr/bin/env bash
# .claude/scripts/ci-apt-ubuntu-only.sh and its use in .github/workflows/ci.yml: before a browser job runs Playwright's
# apt-get update, every package source that is not Ubuntu's own is switched off, so a source the job does not need (15 Dec
# 2026: packages.microsoft.com answered 403) cannot fail the job. Runs against a copy of the runner's /etc/apt layout in a
# temporary folder: nothing touches the machine.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
workflow="$repository_root/.github/workflows/ci.yml"
script="$repository_root/.claude/scripts/ci-apt-ubuntu-only.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

echo "ci apt ubuntu only"

# The layout of the GitHub ubuntu runner image: Ubuntu's own sources through the mirror list, plus third-party ones.
new_apt_dir() {
  apt="$work/$1"
  mkdir -p "$apt/sources.list.d"
  printf '# Ubuntu sources have moved to /etc/apt/sources.list.d/ubuntu.sources\n' > "$apt/sources.list"
  cat > "$apt/sources.list.d/ubuntu.sources" <<'SOURCES'
Types: deb
URIs: mirror+file:/etc/apt/apt-mirrors.txt
Suites: resolute resolute-updates resolute-backports resolute-security
Components: main universe restricted multiverse
Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg
SOURCES
}
listing() { (cd "$1/sources.list.d" && printf '%s ' *); }

new_apt_dir runner
printf 'deb [arch=amd64 signed-by=/usr/share/keyrings/microsoft-prod.gpg] https://packages.microsoft.com/ubuntu/26.04/prod resolute main\n' \
  > "$apt/sources.list.d/microsoft-prod.list"
printf 'Types: deb\nURIs: https://packages.microsoft.com/repos/azure-cli/\nSuites: resolute\nComponents: main\n' \
  > "$apt/sources.list.d/azure-cli.sources"
printf 'deb https://ppa.launchpadcontent.net/git-core/ppa/ubuntu resolute main\n' > "$apt/sources.list.d/git-core-ppa.list"
printf 'kept as it is\n' > "$apt/sources.list.d/notes.txt"
status=0
output="$(bash "$script" "$apt" 2>&1)" || status=$?
assert_eq "0" "$status" "the script passes on the runner layout"
assert_eq "azure-cli.sources.disabled git-core-ppa.list.disabled microsoft-prod.list.disabled notes.txt ubuntu.sources " "$(listing "$apt")" \
  "every source that is not Ubuntu's own is disabled and the Ubuntu one stays"
assert_contains "$output" "Disabled package source microsoft-prod.list" "and each disabled source is named in the log"
assert_contains "$(cat "$apt/sources.list.d/microsoft-prod.list.disabled")" "packages.microsoft.com/ubuntu/26.04/prod" \
  "a disabled source keeps its content"

status=0
output="$(bash "$script" "$apt" 2>&1)" || status=$?
assert_eq "0" "$status" "a second run passes"
assert_contains "$output" "nothing to disable" "and has nothing left to do"

# The older layout: Ubuntu's archive in sources.list, as plain deb lines.
apt="$work/classic"
mkdir -p "$apt/sources.list.d"
printf 'deb http://azure.archive.ubuntu.com/ubuntu/ noble main restricted\ndeb http://security.ubuntu.com/ubuntu noble-security main\n' > "$apt/sources.list"
printf 'deb https://packages.microsoft.com/ubuntu/24.04/prod noble main\n' > "$apt/sources.list.d/microsoft-prod.list"
bash "$script" "$apt" > /dev/null
assert_eq "microsoft-prod.list.disabled " "$(listing "$apt")" "with Ubuntu in sources.list the other sources are disabled too"
assert_contains "$(cat "$apt/sources.list")" "azure.archive.ubuntu.com" "and sources.list is not touched"

# An unknown layout: no Ubuntu source is recognised, so nothing may be switched off (the job would lose every source).
apt="$work/unknown"
mkdir -p "$apt/sources.list.d"
printf '# deb http://archive.ubuntu.com/ubuntu resolute main\n' > "$apt/sources.list"
printf 'deb https://mirror.example.org/os resolute main\n' > "$apt/sources.list.d/os.list"
status=0
output="$(bash "$script" "$apt" 2>&1)" || status=$?
assert_eq "0" "$status" "an unknown layout does not fail the script"
assert_eq "os.list " "$(listing "$apt")" "and nothing is disabled when no Ubuntu source is found (a commented line does not count)"
assert_contains "$output" "nothing was changed" "which the log says"

# The workflow: every step that lets Playwright run apt calls the script first, inside the step, before the retry loop.
# The same for the step that calls apt-get itself (Install age, in backup-chain and copied to frontend), and no workflow has another apt step.
age="$(awk '
  /^      - name: / { in_step = ($0 ~ /^      - name: Install age[ \t]*$/) }
  !in_step || /^ *#/ { next }
  /bash "\$GITHUB_WORKSPACE\/\.claude\/scripts\/ci-apt-ubuntu-only\.sh"/ && !call { call = NR }
  /apt-get .*update/ && !update { update = NR }
  END { print (call && update && call < update) ? "yes" : "no" }
' "$workflow")"
assert_eq "yes" "$age" "the Install age step disables the other sources before its apt-get update"
apt_steps="$(cat "$repository_root"/.github/workflows/*.yml | grep -vE '^ *#' | grep -cE 'apt(-get)? .*(update|install)|playwright install' || true)"
assert_eq "10" "$apt_steps" "no workflow has another apt or Playwright install line (protect a new one and update this count)"
# The script is there when it is called: each of these jobs checks the whole repository out (no sparse checkout, no path)
# before the call, so $GITHUB_WORKSPACE/.claude/scripts/ci-apt-ubuntu-only.sh exists.
# shellcheck disable=SC2016
checkouts_program='
  function close_job() { if (calls) { jobs++; if (checkout && checkout < first && !narrowed) ok++ } checkout = 0; first = 0; calls = 0; narrowed = 0; in_checkout = 0 }
  /^  [a-z0-9-]+:[ \t]*$/ { close_job() }
  /^      - name: / { in_checkout = 0 }
  /uses: actions\/checkout@/ && !checkout { checkout = NR; in_checkout = 1 }
  in_checkout && /^ +(sparse-checkout|path|repository|ref):/ { narrowed = 1 }
  /^ *#/ { next }
  /ci-apt-ubuntu-only\.sh"/ { calls++; if (!first) first = NR }
  END { close_job(); printf "%d %d", jobs, ok }
'
checkouts="$(awk "$checkouts_program" "$workflow")"
assert_eq "4 4" "$checkouts" "the four jobs that call the script (backup-chain, frontend, ui-layout, ui-design) check the whole repository out first"
if git -C "$repository_root" ls-files --error-unmatch .claude/scripts/ci-apt-ubuntu-only.sh > /dev/null 2>&1; then
  pass "the script is tracked by git, so a checkout brings it"
else
  fail "the script is tracked by git, so a checkout brings it"
fi
# shellcheck disable=SC2016
steps_program='
  function close_step() {
    if (install) { count++; if (call && loop && call < loop && loop < install) ok++ }
    call = 0; loop = 0; install = 0
  }
  /^      - name: / { close_step() }
  /^ *#/ { next }
  /bash "\$GITHUB_WORKSPACE\/\.claude\/scripts\/ci-apt-ubuntu-only\.sh"/ && !call { call = NR }
  /for attempt in 1 2 3; do/ && !loop { loop = NR }
  /npx playwright install/ && !install { install = NR }
  END { close_step(); printf "%d %d", count, ok }
'
steps="$(awk "$steps_program" "$workflow")"
assert_eq "2 2" "$steps" "both browser jobs (ui-layout, ui-design) disable the other sources before the Playwright install and keep the three attempts"
uses="$(grep -c 'npx playwright install' "$workflow")"
assert_eq "4" "$uses" "no other Playwright install was added without this protection (update this test with a new browser job)"

# The weekly cascade oracle (.github/workflows/cascade-oracle.yml, outside Validate) installs Chromium the same way.
oracle="$repository_root/.github/workflows/cascade-oracle.yml"
assert_eq "1 1" "$(awk "$checkouts_program" "$oracle")" "the cascade oracle checks the whole repository out before it calls the script"
assert_eq "1 1" "$(awk "$steps_program" "$oracle")" "the cascade oracle disables the other sources before the Playwright install and keeps the three attempts"
assert_eq "2" "$(grep -c 'npx playwright install' "$oracle")" "the cascade oracle has no other Playwright install"

finish "ci apt ubuntu only"
