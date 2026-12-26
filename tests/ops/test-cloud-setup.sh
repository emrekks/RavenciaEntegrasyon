#!/usr/bin/env bash
# .claude/scripts/cloud-setup.sh, the setup script of the cloud environment: every version comes from the repository's files (a changed
# file changes what is installed), the packages of the lock files are prepared where cloud-session-start.sh takes them, a step that fails
# or hangs costs only itself, and the script always exits 0. curl, dpkg, docker, dockerd, dotnet, npm and npx are stubs and every
# folder is a temporary one: nothing is downloaded or installed.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
script="$repository_root/.claude/scripts/cloud-setup.sh"
echo "cloud setup"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
stubs="$work/bin"
mkdir -p "$stubs" "$work/home"

# curl: files of the "repository on main" ($SERVED) and Microsoft's installer, for every "--output <file> <url>" or "-o <file> <url>".
cat >"$stubs/curl" <<'SH'
#!/usr/bin/env bash
status=0
while (($#)); do
  case "$1" in
    --output|-o)
      echo "curl $3" >>"$STUB_LOG"
      mkdir -p "$(dirname -- "$2")"
      if [[ "$3" == https://builds.dotnet.microsoft.com/* ]]; then
        [[ -z "${STUB_NO_SDK:-}" ]] || exit 22
        # The installer stand-in: a dotnet in the folder it is told.
        printf '%s\n' 'echo "install $*" >>"$STUB_LOG"' 'mkdir -p "$4" && cp "$STUB_DOTNET" "$4/dotnet"' >"$2"
      elif [[ -f "$SERVED/${3#https://source.invalid/}" ]]; then cp "$SERVED/${3#https://source.invalid/}" "$2"
      else status=22; fi
      shift 3 ;;
    *) shift ;;
  esac
done
exit "$status"
SH
cat >"$stubs/dpkg" <<'SH'
#!/usr/bin/env bash
exit 0
SH
cat >"$stubs/docker" <<'SH'
#!/usr/bin/env bash
echo "docker $*" >>"$STUB_LOG"
if [[ "$1" == info ]]; then [[ -f "$STUB_STATE/dockerd" ]]; exit; fi
[[ "$1" != pull || -z "${STUB_PULL_HANGS:-}" ]] || exec sleep 60
SH
cat >"$stubs/dockerd" <<'SH'
#!/usr/bin/env bash
trap 'rm -f "$STUB_STATE/dockerd"; echo "dockerd stopped" >>"$STUB_LOG"; exit 0' TERM
: >"$STUB_STATE/dockerd"
while true; do sleep 0.1; done
SH
cat >"$work/dotnet" <<'SH'
#!/usr/bin/env bash
echo "dotnet $* in $(basename -- "$PWD")" >>"$STUB_LOG"
SH
cat >"$stubs/npm" <<'SH'
#!/usr/bin/env bash
echo "npm $*" >>"$STUB_LOG"
mkdir -p node_modules/react node_modules/.bin
# What a failed install leaves behind: the command is there, its package may not be whole.
cp "$STUB_PLAYWRIGHT" node_modules/.bin/playwright
[[ -z "${STUB_NO_WEB:-}" ]] || exit 1
SH
# npx and the web's own playwright: two at the same time break each other, so an overlap is written down.
for name in npx playwright; do
  cat >"$work/$name" <<SH
#!/usr/bin/env bash
echo "$name \$* [\${PLAYWRIGHT_BROWSERS_PATH:-no path}]" >>"\$STUB_LOG"
mkdir "\$STUB_STATE/playwright-runs" 2>/dev/null || echo "OVERLAP $name \$*" >>"\$STUB_LOG"
sleep 0.4
rmdir "\$STUB_STATE/playwright-runs" 2>/dev/null || true
SH
done
mv "$work/npx" "$stubs/npx"
chmod +x "$stubs"/* "$work/dotnet" "$work/playwright"

# The files the script reads, as the repository has them; the versions the test expects are read by other means than the script's.
serve() {
  rm -rf "$SERVED"
  (cd "$repository_root" && git ls-files -z -- global.json MarketplaceHub.sln 'Directory.*.props' .config/dotnet-tools.json deploy/compose/compose.yaml \
    src/MarketplaceHub.Web/package.json src/MarketplaceHub.Web/package-lock.json '*.csproj' '*packages.lock.json' \
    | while IFS= read -r -d '' file; do mkdir -p "$SERVED/$(dirname -- "$file")"; cp "$file" "$SERVED/$file"; done)
}
export SERVED="$work/served" STUB_LOG="$work/calls" STUB_STATE="$work" STUB_DOTNET="$work/dotnet" STUB_PLAYWRIGHT="$work/playwright"
mkdir "$work/browsers"
run() {
  : >"$STUB_LOG"
  code=0
  out="$(env -u PLAYWRIGHT_BROWSERS_PATH HOME="$work/home" RAVENCIA_SETUP_BROWSERS_DIR="$work/browsers" RAVENCIA_SETUP_TEST=1 RAVENCIA_SETUP_DIR="$work/prepared" RAVENCIA_SETUP_SOURCE=https://source.invalid \
    RAVENCIA_SETUP_DOTNET_DIR="$work/dotnet-sdk" RAVENCIA_SETUP_DOTNET_LINK="$work/dotnet-link" RAVENCIA_NODE24_BIN="$work/none" \
    PATH="$stubs:$PATH" "$@" bash "$script" 2>&1)" || code=$?
  calls="$(cat "$STUB_LOG")"
}
web="$work/prepared/repo/src/MarketplaceHub.Web"
sdk="$(grep -m1 '"version"' "$repository_root/global.json" | cut -d'"' -f4)"
pg="$(grep -m1 -oE 'postgres:[0-9.]+@sha256:[0-9a-f]+' "$repository_root/deploy/compose/compose.yaml")"
playwright="$(grep -m1 '"@playwright/test"' "$repository_root/src/MarketplaceHub.Web/package.json" | cut -d'"' -f4)"

serve
run
assert_eq 0 "$code" "a green setup exits 0"
assert_contains "$calls" "install --version $sdk --install-dir $work/dotnet-sdk --no-path" "the SDK of global.json ($sdk) is installed"
assert_contains "$calls" "docker pull --quiet $pg" "the image compose.yaml pins is pulled"
assert_not_contains "$calls" "public.ecr.aws" "from Docker Hub, which answered"
assert_contains "$calls" "playwright install chromium [$work/browsers]" "the Chromium of the web's own Playwright, in the folder where the session looks"
assert_contains "$calls" "playwright install-deps chromium" "with its libraries"
assert_not_contains "$calls" "npx" "without npx: two of it at the same time break each other in npm's cache"
assert_not_contains "$calls" "OVERLAP" "and one after the other"
assert_contains "$calls" "dotnet restore MarketplaceHub.sln --locked-mode in repo" "the NuGet packages of the lock files"
assert_contains "$calls" "dotnet tool restore in repo" "and the tools"
assert_contains "$calls" "npm ci" "the web's packages"
missing=""
while IFS= read -r -d '' file; do [[ -f "$work/prepared/repo/$file" ]] || missing+=" $file"; done \
  < <(cd "$repository_root" && git ls-files -z -- '*.csproj' '*packages.lock.json')
assert_eq "" "$missing" "every project and lock file of the repository is there: a new project needs no change here"
if (cd "$web" && sha256sum --check --status node_modules/.cloud-npm-ci.sha256); then pass "node_modules carries the hashes of its lock file"; else fail "node_modules carries the hashes of its lock file"; fi
assert_contains "$calls" "dockerd stopped" "the Docker it started is shut down before the disk is kept"
for name in files libraries sdk packages postgres web chromium chromium-libraries; do
  assert_contains "$(cat "$work/prepared/summary")" "$name: ok" "the summary has $name"
done

sed -i "s/\"version\": \"$sdk\"/\"version\": \"10.0.999\"/" "$SERVED/global.json"
sed -i -E 's/postgres:[0-9.]+@sha256:[0-9a-f]{64}/postgres:18.99@sha256:'"$(printf '0%.0s' {1..64})"'/' "$SERVED/deploy/compose/compose.yaml"
sed -i "s/\"version\": \"$playwright\"/\"version\": \"9.9.9\"/" "$SERVED/src/MarketplaceHub.Web/package-lock.json"
run
assert_contains "$calls" "install --version 10.0.999 " "another SDK in global.json is followed"
assert_contains "$calls" "docker pull --quiet postgres:18.99@sha256:0000" "so is another image"

# Without the web's packages the version of its lock file comes through npx, still one at a time.
run STUB_NO_WEB=1
assert_eq 0 "$code" "a failed npm ci exits 0"
assert_contains "$out" "web: FAILED" "and is said"
assert_contains "$calls" "npx -y playwright@9.9.9 install chromium" "Chromium then comes with npx, in the version of package-lock.json"
assert_contains "$calls" "npx -y playwright@9.9.9 install-deps chromium" "and so do its libraries"
assert_not_contains "$calls" "OVERLAP" "one after the other as well"

serve
run STUB_NO_SDK=1 PLAYWRIGHT_BROWSERS_PATH="$work/elsewhere"
assert_eq 0 "$code" "a failed SDK download exits 0"
assert_contains "$out" "sdk: FAILED" "and is said"
assert_not_contains "$calls" "dotnet restore" "nothing is restored without it"
assert_contains "$out" "web: ok" "the other steps go on"
assert_contains "$calls" "playwright install chromium [$work/elsewhere]" "a browsers folder that is set already is kept"

run STUB_PULL_HANGS=1 SETUP_LIMIT_SECONDS=12
assert_eq 0 "$code" "a download that hangs exits 0"
assert_contains "$out" "postgres: FAILED" "it is stopped at the limit"
assert_contains "$out" "packages: ok" "and costs only itself"
took="$(sed -nE '1s/.*, ([0-9]+) s, .*/\1/p' "$work/prepared/summary")"
if ((took < 40)); then pass "the setup ends near its limit ($took s)"; else fail "the setup ends near its limit ($took s)"; fi

rm "$SERVED/global.json"
run
assert_eq 0 "$code" "without the repository's files it exits 0"
assert_contains "$out" "nothing prepared, the session downloads all itself" "and says what that means"
assert_not_contains "$calls" "npm ci" "and starts nothing"

if [[ "$(uname -s)" != Linux || "$(id -u)" != 0 ]]; then
  mkdir "$work/kept"
  run RAVENCIA_SETUP_TEST= RAVENCIA_SETUP_DIR="$work/kept"
  assert_eq "0|" "$code|$calls" "outside the cloud environment it does nothing"
  assert_dir "$work/kept" "and removes nothing"
fi
serve
: >"$STUB_LOG"
head -n -2 "$script" >"$work/cut.sh"
env RAVENCIA_SETUP_TEST=1 RAVENCIA_SETUP_DIR="$work/cut" PATH="$stubs:$PATH" bash "$work/cut.sh"
assert_eq "" "$(cat "$STUB_LOG")" "a file that was cut short in the download runs nothing"

finish "cloud setup"
