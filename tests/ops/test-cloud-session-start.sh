#!/usr/bin/env bash
# .claude/scripts/cloud-session-start.sh, the SessionStart hook of Claude Code cloud sessions: outside a cloud session
# (CLAUDE_CODE_REMOTE not "true") it leaves without running or writing anything; in one it installs the web packages once
# per lockfile, starts the pinned PostgreSQL, restores NuGet once per input set, hands the variables over through
# CLAUDE_ENV_FILE, writes a pre-push hook that refuses main and still exits 0 when a step fails. npm, docker and dotnet are
# stubs, and the "repository" is a throwaway git clone: the real checkout, Docker and the machine are never touched.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
script="$repository_root/.claude/scripts/cloud-session-start.sh"
echo "cloud session start"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
stubs="$work/bin"
mkdir -p "$stubs" "$work/docker-state"

cat >"$stubs/npm" <<'SH'
#!/usr/bin/env bash
echo "npm $*" >>"$STUB_LOG"
if [[ "${STUB_NPM_STATUS:-0}" != 0 ]]; then echo "npm ERR! simulated failure" >&2; exit "$STUB_NPM_STATUS"; fi
mkdir -p node_modules/.bin
# The web's Playwright: --dry-run names the folders its Chromium has to be in.
cat >node_modules/.bin/playwright <<'CLI'
#!/usr/bin/env bash
[[ "$*" == "install --dry-run chromium" ]] || exit 1
for name in chromium-1260 ffmpeg-1013 chromium_headless_shell-1260; do
  printf 'A browser\n  Install location:    %s/%s\n  Download url:        https://cdn.invalid/x.zip\n\n' "$PLAYWRIGHT_BROWSERS_PATH" "$name"
done
CLI
chmod +x node_modules/.bin/playwright
SH
cat >"$stubs/docker" <<'SH'
#!/usr/bin/env bash
echo "docker $*" >>"$STUB_LOG"
container="$STUB_DOCKER_STATE/container"
case "$1" in
  info|pull|logs) exit 0 ;;
  image) exit 0 ;;
  inspect) [[ -f "$container" ]] || exit 1; cat "$container" ;;
  run) printf 'true %s\n' "$*" >"$container"; echo "c0ffee" ;;
  start) sed -i 's/^false /true /' "$container" ;;
  rm) rm -f "$container" ;;
  exec) if [[ "$*" == *"postgres --version"* ]]; then echo "postgres (PostgreSQL) 18.6"; fi ;;
esac
exit 0
SH
cat >"$stubs/dotnet" <<'SH'
#!/usr/bin/env bash
echo "dotnet $*" >>"$STUB_LOG"
case "$1" in
  --version) if [[ "${STUB_SDK_OK:-1}" == 1 ]]; then echo "10.0.302"; else echo "A compatible .NET SDK was not found." >&2; exit 145; fi ;;
  --list-sdks) echo "10.0.101 [/usr/lib/dotnet/sdk]" ;;
  restore) mkdir -p src/MarketplaceHub.Api/obj && : >src/MarketplaceHub.Api/obj/project.assets.json ;;
esac
exit 0
SH
chmod +x "$stubs"/*

# A small clone with the files the script reads: the web lockfile, the pinned image line and global.json.
repo="$work/repo"
mkdir -p "$repo/src/MarketplaceHub.Web" "$repo/deploy/compose"
printf '{ "name": "web" }\n' >"$repo/src/MarketplaceHub.Web/package.json"
printf '{ "lockfileVersion": 3 }\n' >"$repo/src/MarketplaceHub.Web/package-lock.json"
cp "$repository_root/deploy/compose/compose.yaml" "$repo/deploy/compose/compose.yaml"
cp "$repository_root/global.json" "$repo/global.json"
: >"$repo/MarketplaceHub.sln"
git -C "$repo" init -q
git -C "$repo" -c core.autocrlf=false add -A
git -C "$repo" -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false commit -qm init
pinned="$(sed -nE 's/^[[:space:]]*image: (postgres:[^[:space:]]+@sha256:[0-9a-f]{64})[[:space:]]*$/\1/p' "$repo/deploy/compose/compose.yaml" | head -n 1)"

export STUB_LOG="$work/calls.log" STUB_DOCKER_STATE="$work/docker-state"
home="$work/home"
mkdir -p "$home"

# Outside a cloud session: no output, no call, no file, whatever else is set.
for remote in unset false TRUE 1 ""; do
  status=0
  if [[ "$remote" == unset ]]; then
    out="$(env -u CLAUDE_CODE_REMOTE HOME="$home" CLAUDE_PROJECT_DIR="$repo" CLAUDE_ENV_FILE="$work/env-local" PATH="$stubs:$PATH" \
      bash "$script" 2>&1)" || status=$?
  else
    out="$(env CLAUDE_CODE_REMOTE="$remote" HOME="$home" CLAUDE_PROJECT_DIR="$repo" CLAUDE_ENV_FILE="$work/env-local" PATH="$stubs:$PATH" \
      bash "$script" 2>&1)" || status=$?
  fi
  assert_eq "0" "$status" "CLAUDE_CODE_REMOTE=$remote: exit 0"
  assert_eq "" "$out" "CLAUDE_CODE_REMOTE=$remote: no output"
done
assert_eq "" "$(cat "$STUB_LOG" 2>/dev/null)" "outside a cloud session npm, docker and dotnet are never called"
assert_no_dir "$work/env-local" "no variables file is written"
assert_eq "" "$(ls -A "$home")" "nothing is written under HOME"
assert_no_dir "$repo/src/MarketplaceHub.Web/node_modules" "no node_modules in the clone"
assert_no_dir "$(git -C "$repo" rev-parse --path-format=absolute --git-path hooks)/pre-push" "no pre-push hook"
assert_eq "" "$(git -C "$repo" status --porcelain)" "the clone is unchanged"

remote_run() {
  status=0
  out="$(env CLAUDE_CODE_REMOTE=true HOME="$home" CLAUDE_PROJECT_DIR="$repo" CLAUDE_ENV_FILE="$work/env" \
    PLAYWRIGHT_BROWSERS_PATH="$work/browsers" RAVENCIA_NODE24_BIN="$work/no-node24" RAVENCIA_SETUP_DIR="$work/prepared" PATH="$stubs:$PATH" bash "$script" 2>&1)" || status=$?
}
calls() { grep -c "$1" "$STUB_LOG" || true; }
browser() { mkdir -p "$work/browsers/$1" && : >"$work/browsers/$1/INSTALLATION_COMPLETE"; }
# The machine's image has a Chromium of another Playwright.
browser chromium-1243
browser chromium_headless_shell-1243

remote_run
assert_eq "0" "$status" "cloud session: exit 0"
assert_contains "$out" "- Web: npm ci done" "npm ci runs in the web folder"
assert_contains "$out" "- PostgreSQL: PostgreSQL 18.6 ready on 127.0.0.1:55432" "PostgreSQL is started and named"
assert_contains "$out" "- .NET: dotnet restore and tool restore done; SDK 10.0.302" "NuGet and the tools are restored"
assert_contains "$out" "- Push guard: pre-push hook refuses a push to main" "the push guard is installed"
assert_contains "$(cat "$STUB_LOG")" "docker run -d --name ravencia-test-pg -p 127.0.0.1:55432:5432" "the container publishes on 127.0.0.1:55432 only"
assert_contains "$(grep '^docker run' "$STUB_LOG")" " $pinned " "with the image compose.yaml pins, digest included, from Docker Hub"
assert_contains "$out" "- Environment setup: no record on this machine" "a machine without the environment's setup is said"
assert_contains "$out" "- Git history: full" "a full clone is left as it is"
assert_contains "$(cat "$STUB_LOG")" "dotnet restore MarketplaceHub.sln --locked-mode" "restore runs in locked mode, as Validate"
# shellcheck disable=SC2016 # expanded by the inner bash
connection="$(env -i "$BASH" -c 'source "$1"; printf "%s|%s" "$MARKETPLACEHUB_TEST_CONNECTION" "$FeatureFlags__ExternalWrites"' _ "$work/env")"
assert_eq "Host=127.0.0.1;Port=55432;Database=marketplacehub_test;Username=marketplacehub;Password=development-only;Options=-c jit=off|false" \
  "$connection" "the variables file gives the test connection and the write switch off"

hook="$(git -C "$repo" rev-parse --path-format=absolute --git-path hooks)/pre-push"
status=0
printf 'refs/heads/x 1111 refs/heads/main 0000\n' | bash "$hook" origin url >/dev/null 2>&1 || status=$?
assert_eq "1" "$status" "the pre-push hook refuses main"
status=0
printf 'refs/heads/x 1111 refs/heads/codex/topic 0000\n' | bash "$hook" origin url >/dev/null 2>&1 || status=$?
assert_eq "0" "$status" "and lets a codex/<topic> branch through"

# A second start (resume, clear) with nothing changed: no install, no restore, the same container, one variables block.
remote_run
assert_eq "0" "$status" "second start: exit 0"
assert_eq "1" "$(calls '^npm ci')" "npm ci is skipped while package-lock.json keeps its hash"
assert_eq "1" "$(calls '^dotnet restore')" "dotnet restore is skipped while its inputs keep their hash"
assert_eq "1" "$(calls '^docker run')" "the running container is reused"
assert_eq "1" "$(grep -c '^# ravencia-cloud-env begin$' "$work/env")" "the variables file holds one block"
assert_contains "$out" "npm ci skipped" "and the skip is reported"

# The Playwright line is true for the revision the web's Playwright wants, headless shell included.
install="(cd src/MarketplaceHub.Web && npx playwright install chromium)"
assert_contains "$out" "- Playwright: the web's Chromium is missing (chromium-1260 ffmpeg-1013 chromium_headless_shell-1260)" "another revision is not taken for the web's Chromium"
assert_contains "$out" "$install" "and the command that installs it is named"
browser chromium-1260
browser ffmpeg-1013
mkdir "$work/browsers/chromium_headless_shell-1260"
remote_run
assert_contains "$out" "- Playwright: the web's Chromium is missing (chromium_headless_shell-1260)" "a headless shell whose download did not end is missing"
browser chromium_headless_shell-1260
remote_run
assert_contains "$out" "- Playwright: the web's Chromium is installed ($work/browsers/chromium-1260); visual checks can run" "all of it there: visual checks can run"
rm "$repo/src/MarketplaceHub.Web/node_modules/.bin/playwright"
remote_run
assert_contains "$out" "- Playwright: not known without the web's node_modules" "without the web's Playwright nothing is claimed"

# The node_modules that the environment's setup (cloud-setup.sh) prepared is moved in when it belongs to the clone's two files, and only then.
prepared_web="$work/prepared/repo/src/MarketplaceHub.Web"
prepare() {
  mkdir -p "$prepared_web/node_modules/prepared"
  (cd "$1" && sha256sum package.json package-lock.json) >"$prepared_web/node_modules/.cloud-npm-ci.sha256"
  printf '2026-12-26T10:00:00Z, 100 s, home /root\nweb: ok, 20 s\n' >"$work/prepared/summary"
}
clone_web="$repo/src/MarketplaceHub.Web"
printf '{ "lockfileVersion": 3, "moved": true }\n' >"$clone_web/package-lock.json"
prepare "$clone_web"
remote_run
assert_contains "$out" "- Web: node_modules of the environment's setup moved in" "the prepared node_modules is used"
assert_contains "$out" "- Environment setup: 2026-12-26T10:00:00Z, 100 s, home /root; web: ok, 20 s" "the setup's own summary is shown"
assert_eq "1" "$(calls '^npm ci')" "without npm ci"
assert_dir "$clone_web/node_modules/prepared" "in the clone"
remote_run
assert_contains "$out" "node_modules up to date" "the next start keeps it"
prepare "$clone_web"
printf '{ "lockfileVersion": 3, "newer": true }\n' >"$clone_web/package-lock.json"
remote_run
assert_contains "$out" "- Web: npm ci done" "a clone with another lock file installs its own packages"
assert_eq "2" "$(calls '^npm ci')" "with npm ci"

# A failing install and an SDK global.json does not accept are reported; the session still starts.
printf '{ "lockfileVersion": 3, "changed": true }\n' >"$repo/src/MarketplaceHub.Web/package-lock.json"
export STUB_NPM_STATUS=1 STUB_SDK_OK=0
remote_run
unset STUB_NPM_STATUS STUB_SDK_OK
assert_eq "0" "$status" "failing steps: still exit 0"
assert_contains "$out" "- Web: FAILED: npm ci" "a failed npm ci is named"
assert_contains "$out" "does not satisfy global.json (10.0.302)" "an SDK global.json rejects is named with the wanted version"
assert_contains "$out" "dotnet-install.sh | bash -s -- --version 10.0.302" "with the command that installs it"
assert_contains "$out" "- PostgreSQL: PostgreSQL 18.6 ready" "the other steps still run"

# A shallow clone gets its whole history: tests that compare with main need the merge base.
git -C "$repo" -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false commit -q --allow-empty -m second
shallow="$work/shallow"
git clone -q --depth 1 "file://$repo" "$shallow"
assert_eq "true" "$(git -C "$shallow" rev-parse --is-shallow-repository)" "the test clone starts shallow"
repo="$shallow"
remote_run
assert_eq "0" "$status" "shallow clone: exit 0"
assert_contains "$out" "- Git history: full (the clone was shallow)" "the missing history is fetched"
assert_eq "false" "$(git -C "$shallow" rev-parse --is-shallow-repository)" "and the clone is whole"

finish "cloud session start"
