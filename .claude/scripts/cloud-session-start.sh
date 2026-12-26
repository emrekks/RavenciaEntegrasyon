#!/usr/bin/env bash
# SessionStart hook (.claude/settings.json) for Claude Code cloud sessions; a project thread does not run repository hooks and
# starts it by hand (CLAUDE.md "Cloud sessions"). Locally it leaves at the first line: nothing is
# read, started or written unless CLAUDE_CODE_REMOTE is "true". In a cloud session it makes the clone ready to build and test:
#   - web: npm ci in src/MarketplaceHub.Web, skipped while package.json and package-lock.json keep the hash of the last
#     install (node_modules/.cloud-npm-ci.sha256); the node_modules that the environment's setup prepared for the same two
#     files is moved in instead; Node 24 (/opt/node24/bin, package.json "engines") comes first on PATH;
#   - PostgreSQL 18: a container of the image deploy/compose/compose.yaml pins (the digest Validate tests with) on
#     127.0.0.1:55432 (the VM's own PostgreSQL 16 keeps 5432; the migrations need 18, uuidv7()), with the database, role and
#     password of Validate's backend-postgres lanes. MARKETPLACEHUB_TEST_CONNECTION is set only once it answers, so without
#     it the PostgreSQL tests skip instead of failing;
#   - .NET: dotnet restore --locked-mode and dotnet tool restore, skipped while the restore inputs keep their hash; a missing
#     SDK, or one global.json does not accept, is a warning naming the command that installs the right one;
#   - git: the full history of a shallow clone (tests that compare with main, cascade-allow among them, need the merge base);
#   - a pre-push hook in the clone that refuses a push to main (docs/CI-CD-DEPLOY.md "Bulut oturumları").
# The slow steps run side by side. The variables reach the session's commands through CLAUDE_ENV_FILE (else a file
# to source, named in the output). Every step is best effort: a failure is reported in the output Claude reads at session
# start and never stops the session (exit 0). The cloud environment's setup script (.claude/scripts/cloud-setup.sh) puts the .NET SDK,
# the packages, the PostgreSQL image and the Playwright Chromium on the machine's disk; this script only starts and restores.
[ "${CLAUDE_CODE_REMOTE:-}" = "true" ] || exit 0
set -uo pipefail

root="${CLAUDE_PROJECT_DIR:-}"
[[ -n "$root" ]] || root="$(git rev-parse --show-toplevel 2>/dev/null || pwd -P)"
web="$root/src/MarketplaceHub.Web"
state="${HOME:-/root}/.cache/ravencia-cloud"
logs="$state/logs"
node24="${RAVENCIA_NODE24_BIN:-/opt/node24/bin}"
prepared="${RAVENCIA_SETUP_DIR:-/opt/ravencia}"
pg_container=ravencia-test-pg
pg_port=55432
mkdir -p -- "$logs" 2>/dev/null || { state="$(mktemp -d)"; logs="$state"; }

env_lines=()
quote() { printf "'%s'" "${1//\'/\'\\\'\'}"; }
set_env() { export "$1=$2"; env_lines+=("export $1=$(quote "$2")"); }
prepend_path() { export PATH="$1:$PATH"; env_lines+=("export PATH=$(quote "$1"):\"\$PATH\""); }
run_limited() { local seconds="$1"; shift; if command -v timeout >/dev/null 2>&1; then timeout "$seconds" "$@"; else "$@"; fi; }
last_line() { tail -n 1 "$1" 2>/dev/null | cut -c1-200; }

# Node 24 as in package.json "engines" and Validate; the VM's default is 22.
if [[ -x "$node24/node" ]]; then prepend_path "$node24"; fi
# The SDK of the setup script, also when its folder is not on PATH yet.
if ! command -v dotnet >/dev/null 2>&1; then
  for dir in "${DOTNET_ROOT:-}" /usr/share/dotnet /usr/lib/dotnet "${HOME:-/root}/.dotnet"; do
    if [[ -n "$dir" && -x "$dir/dotnet" ]]; then prepend_path "$dir"; break; fi
  done
fi
if command -v dotnet >/dev/null 2>&1 && [[ -z "${DOTNET_ROOT:-}" ]]; then
  set_env DOTNET_ROOT "$(dirname -- "$(readlink -f -- "$(command -v dotnet)")")"
fi
set_env DOTNET_CLI_TELEMETRY_OPTOUT 1
set_env DOTNET_NOLOGO 1
# Tests never write to a marketplace (Validate and test-pg.sh set the same).
set_env FeatureFlags__ExternalWrites false

web_step() {
  [[ -f "$web/package-lock.json" ]] || { echo "skipped: no src/MarketplaceHub.Web/package-lock.json"; return 0; }
  command -v npm >/dev/null 2>&1 || { echo "FAILED: npm not found"; return 1; }
  local marker="node_modules/.cloud-npm-ci.sha256"
  if (cd "$web" && sha256sum --check --status "$marker") 2>/dev/null; then
    echo "node_modules up to date (package-lock.json unchanged), npm ci skipped"
    return 0
  fi
  rm -f -- "${web:?}/$marker"
  # A rename on the machine's own disk takes no time; npm ci unpacks every package again.
  local ready="$prepared/repo/src/MarketplaceHub.Web/node_modules"
  if [[ -d "$ready" ]] && (cd "$web" && sha256sum --check --status "$ready/${marker##*/}") 2>/dev/null \
    && rm -rf -- "${web:?}/node_modules" && mv -- "$ready" "$web/node_modules" 2>>"$logs/npm-ci.log"; then
    echo "node_modules of the environment's setup moved in (same package-lock.json), npm ci skipped"
    return 0
  fi
  if (cd "$web" && run_limited 420 npm ci --no-audit --no-fund --prefer-offline) >"$logs/npm-ci.log" 2>&1; then
    (cd "$web" && sha256sum package.json package-lock.json >"$marker") || true
    echo "npm ci done (node $(node --version 2>/dev/null || echo '?'))"
  else
    echo "FAILED: npm ci ($logs/npm-ci.log: $(last_line "$logs/npm-ci.log"))"
    return 1
  fi
}

pg_step() {
  rm -f -- "$state/pg-ready"
  command -v docker >/dev/null 2>&1 || { echo "FAILED: docker not found; the PostgreSQL tests stay skipped"; return 1; }
  if ! docker info >/dev/null 2>&1; then
    local sudo=()
    [[ "$(id -u)" == 0 ]] || sudo=(sudo -n)
    if command -v dockerd >/dev/null 2>&1; then
      # Detached (own session, no inherited output): the hook does not wait for it and its timeout does not stop it.
      if command -v setsid >/dev/null 2>&1; then
        "${sudo[@]}" setsid dockerd >"$logs/dockerd.log" 2>&1 </dev/null &
      else
        "${sudo[@]}" nohup dockerd >"$logs/dockerd.log" 2>&1 </dev/null &
      fi
      for _ in $(seq 1 150); do docker info >/dev/null 2>&1 && break; sleep 0.2; done
    fi
    docker info >/dev/null 2>&1 || {
      echo "FAILED: the Docker daemon does not answer ($logs/dockerd.log); the PostgreSQL tests stay skipped"
      return 1
    }
  fi
  local pinned digest current="" ref="" candidate
  pinned="$(sed -nE 's/^[[:space:]]*image: (postgres:[^[:space:]]+@sha256:[0-9a-f]{64})[[:space:]]*$/\1/p' \
    "$root/deploy/compose/compose.yaml" 2>/dev/null | head -n 1)"
  [[ -n "$pinned" ]] || { echo "FAILED: no pinned postgres image in deploy/compose/compose.yaml"; return 1; }
  digest="${pinned#*@}"
  # An earlier start's container is reused while it runs the pinned digest and replaced once compose.yaml moved on.
  current="$(docker inspect -f '{{.State.Running}} {{.Config.Image}}' "$pg_container" 2>/dev/null || true)"
  if [[ -n "$current" && "$current" != *"$digest"* ]]; then
    docker rm -f "$pg_container" >>"$logs/pg.log" 2>&1
    current=""
  fi
  if [[ -z "$current" ]]; then
    # Docker Hub first: the layers of Amazon's public copy come from a cloudfront.net host the cloud network does not allow.
    for candidate in "$pinned" "public.ecr.aws/docker/library/$pinned"; do
      if docker image inspect "$candidate" >/dev/null 2>&1; then ref="$candidate"; break; fi
    done
    if [[ -z "$ref" ]]; then
      for candidate in "$pinned" "public.ecr.aws/docker/library/$pinned"; do
        if run_limited 240 docker pull --quiet "$candidate" >>"$logs/pg.log" 2>&1; then ref="$candidate"; break; fi
      done
    fi
    [[ -n "$ref" ]] || { echo "FAILED: could not pull $pinned ($logs/pg.log); the PostgreSQL tests stay skipped"; return 1; }
    docker run -d --name "$pg_container" -p "127.0.0.1:$pg_port:5432" \
      -e POSTGRES_DB=marketplacehub_test -e POSTGRES_USER=marketplacehub -e POSTGRES_PASSWORD=development-only \
      -e POSTGRES_INITDB_ARGS=--no-sync \
      "$ref" -c fsync=off -c synchronous_commit=off -c full_page_writes=off -c max_connections=200 >>"$logs/pg.log" 2>&1 \
      || { echo "FAILED: docker run ($logs/pg.log: $(last_line "$logs/pg.log"))"; return 1; }
  elif [[ "$current" == false* ]]; then
    docker start "$pg_container" >>"$logs/pg.log" 2>&1 || { echo "FAILED: docker start ($logs/pg.log)"; return 1; }
  fi
  # Over TCP: the image's first-run initialisation listens on the socket only, so a socket check could pass too early.
  local deadline=$((SECONDS + 60))
  while ((SECONDS < deadline)); do
    if docker exec "$pg_container" pg_isready -h 127.0.0.1 -U marketplacehub -d marketplacehub_test >/dev/null 2>&1; then
      printf '%s\n' "Host=127.0.0.1;Port=$pg_port;Database=marketplacehub_test;Username=marketplacehub;Password=development-only;Options=-c jit=off" \
        >"$state/pg-ready"
      echo "PostgreSQL $(docker exec "$pg_container" postgres --version 2>/dev/null | sed -E 's/^[^0-9]*([0-9][0-9.]*).*/\1/') ready on 127.0.0.1:$pg_port ($pinned)"
      return 0
    fi
    sleep 0.2
  done
  docker logs --tail 20 "$pg_container" >>"$logs/pg.log" 2>&1
  echo "FAILED: PostgreSQL did not answer within 60 s ($logs/pg.log)"
  return 1
}

dotnet_step() {
  local wanted hint sdk
  wanted="$(sed -nE 's/.*"version"[[:space:]]*:[[:space:]]*"([^"]+)".*/\1/p' "$root/global.json" 2>/dev/null | head -n 1)"
  hint="curl -fsSL https://builds.dotnet.microsoft.com/dotnet/scripts/v1/dotnet-install.sh | bash -s -- --version ${wanted:-<global.json>} --install-dir /usr/share/dotnet && ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet"
  if ! command -v dotnet >/dev/null 2>&1; then
    echo "WARNING: no .NET SDK, so no backend build or test. The environment's setup script installs it; in this session: $hint"
    return 1
  fi
  if ! sdk="$(cd "$root" && dotnet --version 2>/dev/null)"; then
    echo "WARNING: the installed .NET SDK ($(dotnet --list-sdks 2>/dev/null | awk '{print $1}' | paste -sd ' ' -)) does not satisfy global.json ($wanted); install it: $hint"
    return 1
  fi
  local marker="$state/dotnet-restore.sha256" inputs
  inputs="$(cd "$root" && git ls-files -z -- '*.csproj' '*packages.lock.json' 'Directory.*.props' global.json \
    .config/dotnet-tools.json MarketplaceHub.sln 2>/dev/null | xargs -0 -r sha256sum | sha256sum | cut -d' ' -f1)"
  inputs="$inputs $sdk"
  if [[ -f "$marker" && "$(cat "$marker")" == "$inputs" && -f "$root/src/MarketplaceHub.Api/obj/project.assets.json" ]]; then
    echo "NuGet restore up to date (restore inputs unchanged), skipped; SDK $sdk"
    return 0
  fi
  rm -f -- "$marker"
  if (cd "$root" && run_limited 360 dotnet restore MarketplaceHub.sln --locked-mode && run_limited 60 dotnet tool restore) \
    >"$logs/dotnet-restore.log" 2>&1; then
    printf '%s\n' "$inputs" >"$marker"
    echo "dotnet restore and tool restore done; SDK $sdk"
  else
    echo "FAILED: dotnet restore ($logs/dotnet-restore.log: $(last_line "$logs/dotnet-restore.log"))"
    return 1
  fi
}

history_step() {
  [[ "$(git -C "$root" rev-parse --is-shallow-repository 2>/dev/null)" == true ]] || { echo "full"; return 0; }
  if run_limited 180 git -C "$root" fetch --quiet --unshallow origin >"$logs/git-history.log" 2>&1; then
    echo "full (the clone was shallow)"
  else
    echo "FAILED: git fetch --unshallow ($logs/git-history.log: $(last_line "$logs/git-history.log")); tests that compare with main can fail"
    return 1
  fi
}

guard_step() {
  local hooks hook
  hooks="$(git -C "$root" rev-parse --path-format=absolute --git-path hooks 2>/dev/null)" || { echo "skipped: not a git clone"; return 0; }
  hook="$hooks/pre-push"
  if [[ -e "$hook" ]] && ! grep -q 'ravencia-cloud-push-guard' "$hook" 2>/dev/null; then
    echo "skipped: the clone has a pre-push hook of its own"
    return 0
  fi
  mkdir -p -- "$hooks" && cat >"$hook" <<'HOOK' && chmod +x "$hook" && echo "pre-push hook refuses a push to main"
#!/usr/bin/env bash
# ravencia-cloud-push-guard, written by .claude/scripts/cloud-session-start.sh in a Claude Code cloud session's clone: that
# session never pushes main; it pushes its own codex/<topic> branch and ship.yml takes it to main (docs/CI-CD-DEPLOY.md "Bulut oturumları").
while read -r _local_ref _local_sha remote_ref _remote_sha; do
  if [ "$remote_ref" = "refs/heads/main" ]; then
    echo "Refused: a cloud session never pushes main. Push your own codex/<topic> branch (docs/CI-CD-DEPLOY.md, Bulut oturumları)." >&2
    exit 1
  fi
done
exit 0
HOOK
}

web_step >"$state/web.status" 2>>"$logs/steps.log" &
pg_step >"$state/pg.status" 2>>"$logs/steps.log" &
dotnet_step >"$state/dotnet.status" 2>>"$logs/steps.log" &
history_step >"$state/history.status" 2>>"$logs/steps.log" &
guard_status="$(guard_step 2>&1)"
wait

pg_note=""
if [[ -s "$state/pg-ready" ]]; then
  set_env MARKETPLACEHUB_TEST_CONNECTION "$(head -n 1 "$state/pg-ready")"
  pg_note=" MARKETPLACEHUB_TEST_CONNECTION is set, so a bare dotnet test runs every PostgreSQL test too: pass --filter."
fi
# The web's Playwright itself names the folders its Chromium has to be in (the browser, its headless shell, ffmpeg): another revision
# there does not start with it, and Playwright writes INSTALLATION_COMPLETE only at the end of a download.
playwright_status() {
  local cli="$web/node_modules/.bin/playwright" folders folder missing=""
  local install="(cd src/MarketplaceHub.Web && npx playwright install chromium)"
  [[ -x "$cli" ]] || { echo "not known without the web's node_modules; after npm ci: $install"; return; }
  folders="$(run_limited 20 "$cli" install --dry-run chromium 2>>"$logs/steps.log" | sed -nE 's/^ *Install location: +//p')"
  [[ -n "$folders" ]] || { echo "FAILED: playwright install --dry-run named no folder ($logs/steps.log); install: $install"; return; }
  while IFS= read -r folder; do
    [[ -f "$folder/INSTALLATION_COMPLETE" ]] || missing+=" ${folder##*/}"
  done <<<"$folders"
  if [[ -z "$missing" ]]; then echo "the web's Chromium is installed ($(head -n 1 <<<"$folders")); visual checks can run"
  else echo "the web's Chromium is missing (${missing# }); before a visual check (npm run test:layout and the like): $install"; fi
}
playwright="$(playwright_status)"

env_file="${CLAUDE_ENV_FILE:-}"
env_note="written to CLAUDE_ENV_FILE"
if [[ -z "$env_file" ]]; then
  env_file="$state/session-env.sh"
  env_note="CLAUDE_ENV_FILE unset: run 'source $env_file' before building or testing"
fi
# One block of this script's lines in the file: a later start (resume, clear) replaces it instead of adding another.
{
  if [[ -f "$env_file" ]]; then sed '/^# ravencia-cloud-env begin$/,/^# ravencia-cloud-env end$/d' "$env_file"; fi
  echo "# ravencia-cloud-env begin"
  printf '%s\n' "${env_lines[@]}"
  echo "# ravencia-cloud-env end"
} >"$state/env.tmp" && cat "$state/env.tmp" >"$env_file" || env_note="FAILED to write $env_file"

status_of() { head -n 3 "$state/$1.status" 2>/dev/null | paste -sd ' ' - | grep . || echo "no result (see $logs/steps.log)"; }
echo "Cloud session setup (.claude/scripts/cloud-session-start.sh, ${SECONDS} s; logs in $logs):"
echo "- Environment setup: $(paste -sd ';' "$prepared/summary" 2>/dev/null | sed 's/;/; /g' | grep . || echo "no record on this machine (the setup box: docs/CI-CD-DEPLOY.md, Bulut oturumları)")"
echo "- Web: $(status_of web)"
echo "- PostgreSQL: $(status_of pg)$pg_note"
echo "- .NET: $(status_of dotnet)"
echo "- Git history: $(status_of history)"
echo "- Push guard: $guard_status"
echo "- Playwright: $playwright"
echo "- Variables: $env_note"
echo "Rules: CLAUDE.md \"Cloud sessions\" (push your own codex/<topic> branch, never main; ship with .claude/scripts/cloud-ship.sh <topic>)."
exit 0
