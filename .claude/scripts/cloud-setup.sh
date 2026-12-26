#!/usr/bin/env bash
# The setup script of the Claude Code cloud environment (docs/CI-CD-DEPLOY.md "Bulut oturumları"). The environment's own box only
# downloads this file from main and runs it, as root on Ubuntu 24.04, before a session starts; the machine's disk is then kept for later
# sessions, but only when it ends within about five minutes. It puts on that disk what .claude/scripts/cloud-session-start.sh needs:
#   - the .NET SDK of global.json in /usr/share/dotnet, and the NuGet packages of the lock files in root's package folder;
#   - the PostgreSQL image of deploy/compose/compose.yaml;
#   - node_modules of the web's package-lock.json (moved into the clone by the session's start) and npm's cache;
#   - the Chromium of the web's Playwright version, with its system libraries.
# Every version is read from the repository's files on main, so nothing here has to follow an update. The steps run side by side and each
# is best effort: what fails is said, the session downloads it itself, and the script always exits 0 (else no session would start).
# What is not done after SETUP_LIMIT_SECONDS is stopped, so that the rest is kept. Logs and the summary: /opt/ravencia.
# shellcheck disable=SC2329,SC1003 # the steps are called by name, through step; one backslash for tr is meant
set -uo pipefail

prepared="${RAVENCIA_SETUP_DIR:-/opt/ravencia}"
source_url="${RAVENCIA_SETUP_SOURCE:-https://raw.githubusercontent.com/emrekks/RavenciaEntegrasyon/main}"
dotnet_dir="${RAVENCIA_SETUP_DOTNET_DIR:-/usr/share/dotnet}"
dotnet_link="${RAVENCIA_SETUP_DOTNET_LINK:-/usr/local/bin/dotnet}"
node24="${RAVENCIA_NODE24_BIN:-/opt/node24/bin}"
limit="${SETUP_LIMIT_SECONDS:-270}"
repo="$prepared/repo"
web="$repo/src/MarketplaceHub.Web"
logs="$prepared/logs"
# The machine's image keeps its browsers here and the session looks for them here (its PLAYWRIGHT_BROWSERS_PATH), whether or not this
# script is started with that variable; without the folder Playwright's own default is the same for both.
image_browsers="${RAVENCIA_SETUP_BROWSERS_DIR:-/opt/pw-browsers}"
if [[ -z "${PLAYWRIGHT_BROWSERS_PATH:-}" && -d "$image_browsers" ]]; then export PLAYWRIGHT_BROWSERS_PATH="$image_browsers"; fi
export DEBIAN_FRONTEND=noninteractive DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 MSBUILDDISABLENODEREUSE=1

# limited <command>: stopped when the time of the whole setup is over.
limited() {
  local left=$((limit - SECONDS))
  ((left > 0)) || { echo "no time left for: $1"; return 124; }
  timeout -k 5 "$left" "$@"
}
# step <name> <function>: runs it with its own log and leaves "<name>: ok, 41 s" for the summary.
step() {
  local began=$SECONDS result=ok
  "$2" >"$logs/$1.log" 2>&1 || result="FAILED ($logs/$1.log)"
  echo "$1: $result, $((SECONDS - began)) s" >"$logs/$1.status"
  [[ "$result" == ok ]]
}
# fetch <path>...: files of the repository on main into $repo, all at once.
fetch() {
  local path args=() missing=0
  for path in "$@"; do args+=(--output "$repo/$path" "$source_url/$path"); done
  limited curl -fsSL --retry 3 --parallel --create-dirs "${args[@]}"
  for path in "$@"; do [[ -s "$repo/$path" ]] || { echo "missing: $path"; missing=1; }; done
  return "$missing"
}

files_step() {
  local projects=() project
  fetch global.json MarketplaceHub.sln Directory.Build.props Directory.Packages.props .config/dotnet-tools.json \
    deploy/compose/compose.yaml src/MarketplaceHub.Web/package.json src/MarketplaceHub.Web/package-lock.json || return 1
  # The solution names the projects; each has its lock file beside it.
  while IFS= read -r project; do
    projects+=("$project" "${project%/*}/packages.lock.json")
  done < <(grep -oE '"[^"]+\.csproj"' "$repo/MarketplaceHub.sln" | tr -d '"\r' | tr '\\' '/')
  ((${#projects[@]})) && fetch "${projects[@]}"
}
sdk_version() { sed -nE 's/.*"version"[[:space:]]*:[[:space:]]*"([^"]+)".*/\1/p' "$repo/global.json" | head -n 1; }
pg_image() {
  sed -nE 's/^[[:space:]]*image: (postgres:[^[:space:]]+@sha256:[0-9a-f]{64})[[:space:]]*$/\1/p' "$repo/deploy/compose/compose.yaml" | head -n 1
}
playwright_version() {
  sed -nE '/^ *"node_modules\/playwright": \{/,/\}/s/^ *"version": "([^"]+)".*/\1/p' "$web/package-lock.json" | head -n 1
}

# The system libraries .NET needs; most images have them already, and then apt's slow update is left out.
libraries_step() {
  local packages=(ca-certificates libc6 libgcc-s1 libgssapi-krb5-2 libicu74 libssl3t64 libstdc++6 tzdata zlib1g)
  if dpkg -s "${packages[@]}" >/dev/null 2>&1; then echo "all installed"; return 0; fi
  # One apt source outside the allowed network fails the update, the others are read all the same.
  limited apt-get update -qq || true
  limited apt-get install -y -qq --no-install-recommends "${packages[@]}"
}
sdk_step() {
  local version
  version="$(sdk_version)"
  [[ -n "$version" ]] || { echo "no version in global.json"; return 1; }
  limited curl -fsSL --retry 3 -o "$prepared/dotnet-install.sh" https://builds.dotnet.microsoft.com/dotnet/scripts/v1/dotnet-install.sh \
    && limited bash "$prepared/dotnet-install.sh" --version "$version" --install-dir "$dotnet_dir" --no-path \
    && ln -sf "$dotnet_dir/dotnet" "$dotnet_link"
}
packages_step() {
  cd "$repo" && export DOTNET_ROOT="$dotnet_dir" PATH="$dotnet_dir:$PATH" || return 1
  limited dotnet restore MarketplaceHub.sln --locked-mode && limited dotnet tool restore
}
postgres_step() {
  local image own_dockerd="" status=1 candidate
  image="$(pg_image)"
  [[ -n "$image" ]] || { echo "no pinned image in compose.yaml"; return 1; }
  if ! docker info >/dev/null 2>&1; then
    dockerd >"$logs/dockerd.log" 2>&1 &
    own_dockerd=$!
    for _ in $(seq 1 150); do docker info >/dev/null 2>&1 && break; sleep 0.2; done
  fi
  # Docker Hub first: the layers of Amazon's copy come from a host the cloud network does not allow.
  for candidate in "$image" "public.ecr.aws/docker/library/$image"; do
    limited docker pull --quiet "$candidate" && { status=0; break; }
  done
  # What is kept is a copy of the disk: the Docker started here is shut down cleanly first.
  if [[ -n "$own_dockerd" ]]; then kill "$own_dockerd" 2>/dev/null; wait "$own_dockerd"; fi
  return "$status"
}
web_step() {
  [[ -x "$node24/node" ]] && export PATH="$node24:$PATH"
  cd "$web" || return 1
  rm -rf -- node_modules
  # The marker cloud-session-start.sh writes after its own npm ci: the hashes of the two files this node_modules belongs to.
  limited npm ci --no-audit --no-fund && sha256sum package.json package-lock.json >node_modules/.cloud-npm-ci.sha256
}
# playwright <arguments>: the Playwright that the web step has just installed; npx only when that step failed. Two npx of one package at
# the same time break each other (they unpack into one folder of npm's cache), so the steps that call this never run side by side.
playwright() {
  local version
  [[ -x "$node24/node" ]] && export PATH="$node24:$PATH"
  cd "$web" || return 1
  if [[ -f node_modules/.cloud-npm-ci.sha256 && -x node_modules/.bin/playwright ]]; then limited node_modules/.bin/playwright "$@"; return; fi
  version="$(playwright_version)"
  [[ -n "$version" ]] || { echo "no playwright in package-lock.json"; return 1; }
  # Outside the web folder: a half-installed node_modules there would be taken for the package.
  cd "$prepared" && limited npx -y "playwright@$version" "$@"
}
chromium_step() { playwright install chromium; }
chromium_libraries_step() { playwright install-deps chromium; }

setup() {
  if [[ -z "${RAVENCIA_SETUP_TEST:-}" ]] && [[ "$(uname -s)" != Linux || "$(id -u)" != 0 ]]; then
    echo "cloud-setup.sh is for the cloud environment only (root on Linux): nothing done"
    return
  fi
  rm -rf -- "$prepared"
  mkdir -p -- "$logs" "$repo" || return
  if ! step files files_step; then
    echo "warning: the repository's files could not be read from $source_url; nothing prepared, the session downloads all itself"
  else
    local libraries web_packages
    step libraries libraries_step & libraries=$!
    # Without the SDK there is nothing to restore with.
    { step sdk sdk_step && step packages packages_step; } &
    step postgres postgres_step &
    step web web_step & web_packages=$!
    # Chromium comes with the web's own Playwright, and its libraries after it (see playwright) and after .NET's: apt runs one at a time.
    wait "$web_packages"
    step chromium chromium_step
    wait "$libraries"
    step chromium-libraries chromium_libraries_step
    wait
  fi
  # One line for the session's start: when, how long, for which home folder (the caches are in it), and each step.
  { echo "$(date -u +%FT%TZ), $SECONDS s, home ${HOME:-?}"; cat "$logs"/*.status; } >"$prepared/summary"
  cat "$prepared/summary"
  ((SECONDS <= 290)) || echo "warning: longer than about 5 minutes, so the machine is not kept and every session starts with this setup"
}

# Called on the last line: a download that was cut short runs nothing.
setup
exit 0
