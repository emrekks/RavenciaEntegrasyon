#!/usr/bin/env bash
# The web-only release of deploy/scripts/fast-deploy.sh: which releases count as web-only
# (deploy/scripts/release-scope.sh), and a stubbed run of fast-deploy.sh against a throwaway repository whose
# docker, sudo and curl are fakes that keep the containers' images, image IDs and Compose hashes in files.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
# shellcheck source=deploy/scripts/release-scope.sh
source "$repository_root/deploy/scripts/release-scope.sh"

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
export GIT_AUTHOR_NAME=ops-test GIT_AUTHOR_EMAIL=ops-test@example.invalid
export GIT_COMMITTER_NAME=ops-test GIT_COMMITTER_EMAIL=ops-test@example.invalid
export GIT_CONFIG_NOSYSTEM=1

repo="$work/repo"
git init --quiet --initial-branch=main "$repo"
mkdir -p -- "$repo/deploy/scripts" "$repo/deploy/compose" "$repo/deploy/caddy" "$repo/src/MarketplaceHub.Web/src" \
  "$repo/src/MarketplaceHub.Api" "$repo/src/MarketplaceHub.Web/release-notes" "$repo/docs" "$repo/mobile/ios" "$repo/.github/workflows"
cp -- "$repository_root"/deploy/scripts/{fast-deploy.sh,lib.sh,release-scope.sh,api-rollover.sh,release-note-times.sh} "$repo/deploy/scripts/"
: > "$repo/deploy/compose/compose.yaml"
: > "$repo/deploy/compose/compose.production.yaml"
echo web > "$repo/src/MarketplaceHub.Web/src/app.ts"
echo api > "$repo/src/MarketplaceHub.Api/Program.cs"
printf '%s\n' deploy/secrets/ src/MarketplaceHub.Web/release-notes/.times.json'*' > "$repo/.gitignore"
echo note > "$repo/src/MarketplaceHub.Web/release-notes/2026-12-25-eski.md"
commit() {
  git -C "$repo" add --all
  git -C "$repo" commit --quiet -m "$1"
  git -C "$repo" rev-parse HEAD
}
change() { printf '%s\n' "$2" >> "$repo/$1"; commit "$1"; }
rev_base="$(commit base)"

# scope_is <web-only|full> <from> <to> <name>
scope_is() {
  local actual=full
  if web_only_change "$2" "$3"; then actual=web-only; fi
  assert_eq "$1" "$actual" "$4"
}

echo "release scope"
git -C "$repo" checkout --quiet -b scope
cd "$repo"
web_rev="$(change src/MarketplaceHub.Web/src/app.ts 1)"
scope_is web-only "$rev_base" "$web_rev" "a web app change is web-only"
md_rev="$(change CLAUDE.md note)"
docs_rev="$(change docs/x.md note)"
caddy_rev="$(change deploy/caddy/Caddyfile.production x)"
scope_is web-only "$rev_base" "$caddy_rev" "web, root *.md, docs and edge files together are web-only"
api_rev="$(change src/MarketplaceHub.Api/Program.cs 1)"
scope_is full "$caddy_rev" "$api_rev" "an API change is not web-only"
scope_is full "$rev_base" "$api_rev" "a range with one API change is not web-only"
mkdir -p -- "$repo/.github/live-checks"
change mobile/ios/App.swift x >/dev/null
ios_rev="$(change .github/workflows/ios.yml x)"
scope_is web-only "$api_rev" "$ios_rev" "the iOS app and its workflow are web-only"
change .github/live-checks/open-orders.sql x >/dev/null
query_rev="$(change .github/workflows/live-check.yml x)"
scope_is web-only "$ios_rev" "$query_rev" "a live check query and its workflow are web-only: nothing restarts for one"
ci_rev="$(change .github/workflows/other.yml x)"
scope_is full "$query_rev" "$ci_rev" "another workflow is not web-only"
script_rev="$(change deploy/scripts/lib.sh '# x')"
scope_is full "$ci_rev" "$script_rev" "a deploy script change is not web-only"
nested_md_rev="$(change src/MarketplaceHub.Api/README.md x)"
scope_is full "$script_rev" "$nested_md_rev" "a *.md outside the web paths is not web-only"
git mv src/MarketplaceHub.Api/Program.cs src/MarketplaceHub.Web/src/Program.cs
rename_rev="$(commit rename)"
scope_is full "$nested_md_rev" "$rename_rev" "a rename out of the API is not web-only"
scope_is full "$web_rev" "$web_rev" "an empty range is not web-only"
: "$md_rev" "$docs_rev"

# Scan A-8: one input list. A change under skills/ alone (embedded in the build, read by the tests) changes the backend
# hash Validate keys its backend jobs on and is not a web-only release; a web change leaves the backend hash alone.
# Every backend input, whatever its name, is never web-only.
skills_base="$(git -C "$repo" rev-parse HEAD)"
mkdir -p -- "$repo/skills/demo"
skills_rev="$(change skills/demo/SKILL.md 'a skill')"
assert_eq true "$([[ "$(backend_inputs_hash "$skills_base")" != "$(backend_inputs_hash "$skills_rev")" ]] && echo true || echo false)" \
  "a skills/-only change changes the backend hash"
scope_is full "$skills_base" "$skills_rev" "a skills/-only change is not web-only"
web_only_rev="$(change src/MarketplaceHub.Web/src/app.ts 2)"
assert_eq "$(backend_inputs_hash "$skills_rev")" "$(backend_inputs_hash "$web_only_rev")" "a web change leaves the backend hash alone"
assert_eq true "$([[ "$(frontend_inputs_hash "$skills_rev")" != "$(frontend_inputs_hash "$web_only_rev")" ]] && echo true || echo false)" \
  "a web change changes the frontend hash"
# The two lists agree: no backend input lies under a path the web-only release skips, and the web app is not one.
for input in "${backend_input_paths[@]}"; do
  assert_eq true "$(backend_input_file "$input" && echo true || echo false)" "$input is a backend input"
  case "$input" in
    src/MarketplaceHub.Web|src/MarketplaceHub.Web/*|deploy/caddy|deploy/caddy/*|.claude|.claude/*|docs|docs/*|mobile|mobile/*|.github/workflows/ios.yml|.github/live-checks|.github/live-checks/*|.github/workflows/live-check.yml) fail "$input is also a web-only path" ;;
    */*) ;;
    *.md) fail "$input is also a web-only path" ;;
  esac
done
assert_eq false "$(backend_input_file src/MarketplaceHub.Web/src/app.ts && echo true || echo false)" "the web app is not a backend input"
# Validate's hash step reads the same functions instead of a list of its own.
ci_hash_step="$(cat "$repository_root/.github/workflows/ci.yml")"
assert_contains "$ci_hash_step" 'source deploy/scripts/release-scope.sh' "ci.yml sources release-scope.sh"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$ci_hash_step" 'backend="$(backend_inputs_hash HEAD)"' "ci.yml hashes the backend inputs of release-scope.sh"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$ci_hash_step" 'frontend="$(frontend_inputs_hash HEAD)"' "ci.yml hashes the frontend inputs of release-scope.sh"
assert_not_contains "$ci_hash_step" 'git ls-tree -r HEAD --' "ci.yml keeps no input list of its own"
cd - >/dev/null
git -C "$repo" checkout --quiet main

# ---- Stubbed fast-deploy.sh ------------------------------------------------------------------------------------
mkdir -p -- "$repo/deploy/secrets"
for name in postgres_password.txt app_db_connection.txt credential_key.txt dp_certificate.pfx dp_certificate_password.txt \
  production.env alert_sync_token.txt apns_key.txt alert_webhook_url.txt; do
  echo x > "$repo/deploy/secrets/$name"
done
echo 'x;Maximum Pool Size=25' > "$repo/deploy/secrets/app_db_connection.txt"

bin="$work/bin"
state="$work/docker"
mkdir -p -- "$bin" "$state"
cat > "$bin/sudo" <<'STUB'
#!/usr/bin/env bash
[[ "${1:-}" != -n ]] || shift
exec "$@"
STUB
# FAKE_FRONTEND_FAILURES: the frontend root answers "could not connect" (curl exit 7) that many times first (a caddy
# that does not listen yet); "always" never serves it. Every call's arguments go to $FAKE_DOCKER_STATE/curl-calls.
cat > "$bin/curl" <<'STUB'
#!/usr/bin/env bash
echo "curl $*" >> "$FAKE_DOCKER_STATE/curl-calls"
for arg in "$@"; do
  case "$arg" in
    */health/ready) printf 200; exit 0 ;;
  esac
done
last="${*: -1}"
if [[ "$last" == */ ]]; then
  failures="${FAKE_FRONTEND_FAILURES:-0}" counter="$FAKE_DOCKER_STATE/frontend-tries"
  tries=$(( $(cat "$counter" 2>/dev/null || echo 0) + 1 ))
  echo "$tries" > "$counter"
  if [[ "$failures" == always ]] || (( tries <= failures )); then
    echo "curl: (7) Failed to connect to panel.invalid port 443 after 0 ms: Could not connect to server" >&2
    exit 7
  fi
  printf '<div id="root"></div><script src="/assets/a.js"></script>'
fi
exit 0
STUB
# nice and ionice only note that they were used and run the command (audit OPS-007: the builds run at a low priority).
cat > "$bin/nice" <<'STUB'
#!/usr/bin/env bash
echo "nice $*" >> "$FAKE_DOCKER_STATE/calls"
shift 2
exec "$@"
STUB
cat > "$bin/ionice" <<'STUB'
#!/usr/bin/env bash
echo "ionice $*" >> "$FAKE_DOCKER_STATE/calls"
shift 4
exec "$@"
STUB
# State: <service>.image (tag the container was created from), <service>.id, <service>.hash (config-hash label),
# worker.copies (how many worker copies run; one without it), tags (tag=id lines), compose-hash.<service> (what `config --hash` prints for the image the env names).
cat > "$bin/docker" <<'STUB'
#!/usr/bin/env bash
set -Eeuo pipefail
s="$FAKE_DOCKER_STATE"
echo "docker $*" >> "$s/calls"
containers() { local n=1; [[ "$1" != worker || ! -f "$s/worker.copies" ]] || n="$(cat "$s/worker.copies")"; for ((; n > 0; n--)); do echo "cid-$1"; done; }
tag_id() { awk -F= -v t="$1" '$1 == t { print $2 }' "$s/tags" | tail -n 1; }
set_tag() { echo "$1=$2" >> "$s/tags"; }
if [[ "$1" == compose ]]; then
  args=" $* "
  if [[ "$args" == *" config --hash "* ]]; then
    service="${*: -1}"
    expected="$(cat "$s/compose-hash.$service")"
    # The hash covers the image: only the image the running container names gives its label back.
    [[ "$MARKETPLACEHUB_APP_IMAGE" == "$(cat "$s/$service.image")" ]] || expected="other-image-hash"
    echo "$service $expected"; exit 0
  fi
  [[ "$args" != *" config "* ]] || exit 0
  if [[ "$args" == *" ps -q "* ]]; then containers "${*: -1}"; exit 0; fi
  if [[ "$args" == *" up -d "* ]]; then
    for service in api worker caddy; do
      [[ "$args" == *" $service "* ]] || continue
      image="$MARKETPLACEHUB_APP_IMAGE"
      [[ "$service" != caddy ]] || image="$MARKETPLACEHUB_EDGE_IMAGE"
      echo "$image" > "$s/$service.image"
      tag_id "$image" > "$s/$service.id"
      echo "recreated-$service" > "$s/$service.hash"
    done
    exit 0
  fi
  echo "unexpected compose call: $*" >&2; exit 98
fi
case "$1" in
  ps) for a in "$@"; do [[ "$a" != label=com.docker.compose.service=* ]] || containers "${a##*=}"; done ;;
  inspect)
    format="$3" service="${4#cid-}"
    case "$format" in
      '{{.Config.Image}}') cat "$s/$service.image" ;;
      '{{.Image}}') cat "$s/$service.id" ;;
      *config-hash*) cat "$s/$service.hash" ;;
      *Health*) echo healthy ;;
      '{{.Created}} {{.Id}}') for a in "${@:4}"; do echo "2026-12-26T00:00:00Z $a"; done ;;
      *) echo "unexpected inspect: $*" >&2; exit 98 ;;
    esac ;;
  image)
    case "$2" in
      inspect) id="$(tag_id "${*: -1}")"; [[ -n "$id" ]] || exit 1; echo "$id" ;;
      ls) cut -d= -f1 "$s/tags" | sort -u ;;
      rm) grep -v "^$3=" "$s/tags" > "$s/tags.new" || true; mv "$s/tags.new" "$s/tags" ;;
      prune) ;;
    esac ;;
  tag) set_tag "$3" "$(tag_id "$2")" ;;
  build)
    tag="" file=""
    while (($#)); do case "$1" in -t) tag="$2"; shift 2 ;; -f) file="$2"; shift 2 ;; *) shift ;; esac; done
    [[ "$file" != Dockerfile || -z "${FAKE_FAIL_APP_BUILD:-}" ]] || { echo "app build stopped by the test"; exit 99; }
    # What the edge image build finds of the server's record of release note times.
    [[ "$file" != deploy/caddy/* ]] || cp src/MarketplaceHub.Web/release-notes/.times.json "$s/times-at-build" 2>/dev/null || true
    set_tag "$tag" "sha256:built-${tag##*:}" ;;
  builder) ;;
  *) echo "unexpected docker call: $*" >&2; exit 98 ;;
esac
STUB
chmod +x "$bin"/*

# A stack serving release <rev>: api/worker from app manual-<rev>, caddy from edge manual-<rev>.
serve() {
  local short="${1:0:12}"
  printf '%s\n' "marketplacehub-app:manual-$short=sha256:app-$short" "marketplacehub-edge:manual-$short=sha256:edge-$short" > "$state/tags"
  for service in api worker; do
    echo "marketplacehub-app:manual-$short" > "$state/$service.image"
    echo "sha256:app-$short" > "$state/$service.id"
    echo "hash-$service" > "$state/$service.hash"
    echo "hash-$service" > "$state/compose-hash.$service"
  done
  echo "marketplacehub-edge:manual-$short" > "$state/caddy.image"
  echo "sha256:edge-$short" > "$state/caddy.id"
  echo "hash-caddy" > "$state/caddy.hash"
}
run_deploy() {
  local status=0 output
  : > "$state/calls"
  : > "$state/curl-calls"
  rm -f -- "$state/frontend-tries"
  git -C "$repo" checkout --quiet "$1"
  output="$(PATH="$bin:$PATH" FAKE_DOCKER_STATE="$state" DEPLOY_REVISION="$1" RAVENCIA_DEPLOY_STATE_DIR="$work/deploy-logs" \
    MARKETPLACEHUB_SITE_ADDRESS=https://panel.invalid bash "$repo/deploy/scripts/fast-deploy.sh" 2>&1)" || status=$?
  printf '%s\nexit=%s\n' "$output" "$status"
}

echo "fast-deploy web-only release"
git -C "$repo" checkout --quiet main
rev_one="$(change src/MarketplaceHub.Web/src/app.ts one)"
serve "$rev_base"
result="$(run_deploy "$rev_one")"
calls="$(cat "$state/calls")"
assert_contains "$result" "Release scope: web-only." "a web-only range takes the web-only path"
assert_contains "$result" "exit=0" "the web-only release finishes"
assert_contains "$calls" "docker tag marketplacehub-app:manual-${rev_base:0:12} marketplacehub-app:manual-${rev_one:0:12}" \
  "tags the serving app image with the new revision"
assert_not_contains "$calls" "-f Dockerfile ." "does not build the app image"
assert_contains "$calls" "-f deploy/caddy/Dockerfile.production" "builds the edge image"
assert_contains "$calls" "up -d --no-build --no-deps caddy" "recreates caddy alone"
assert_contains "$result" "Release path: web-only." "the release step takes the web-only path"
assert_not_contains "$calls" "--scale" "a web-only release starts no second api"
assert_not_contains "$calls" "postgres migrate" "runs no migration"
assert_not_contains "$calls" "BACKUP_FORCE" "takes no backup"
assert_eq "marketplacehub-app:manual-${rev_base:0:12}" "$(cat "$state/api.image")" "api keeps its container"
assert_eq "hash-worker" "$(cat "$state/worker.hash")" "worker keeps its container"
assert_eq "marketplacehub-edge:manual-${rev_one:0:12}" "$(cat "$state/caddy.image")" "caddy runs the new edge image"
assert_contains "$(cat "$work/deploy-logs/releases.tsv")" "deploy-web	$rev_one" "records a deploy-web release"
assert_eq "$rev_one" "$(cat "$work/deploy-logs/.last-success")" "records the verified revision"

rev_two="$(change src/MarketplaceHub.Web/src/app.ts two)"
result="$(run_deploy "$rev_two")"
calls="$(cat "$state/calls")"
assert_contains "$result" "Release scope: web-only." "a second web-only release follows the first"
assert_contains "$calls" "docker tag marketplacehub-app:manual-${rev_one:0:12} marketplacehub-app:manual-${rev_two:0:12}" \
  "names the serving release from caddy and the image ID, not the api tag"
tags="$(cut -d= -f1 "$state/tags")"
assert_contains "$tags" "marketplacehub-app:manual-${rev_one:0:12}" "keeps the rollback pair's app tag"
assert_contains "$tags" "marketplacehub-edge:manual-${rev_one:0:12}" "keeps the rollback pair's edge tag"
assert_contains "$tags" "marketplacehub-app:manual-${rev_base:0:12}" "keeps the tag the api container names"
assert_not_contains "$tags" "marketplacehub-edge:manual-${rev_base:0:12}" "prunes older edge tags"
assert_contains "$calls" "nice -n 10" "the builds run under nice"
assert_contains "$calls" "ionice -c 2 -n 7" "the builds run under ionice"
assert_not_contains "$calls" "--cgroup-parent" "no cgroup parent until production.env names one"

echo "fast-deploy keeps the last three releases (N-2)"
rev_three="$(change src/MarketplaceHub.Web/src/app.ts three-b)"
result="$(run_deploy "$rev_three")"
tags="$(cut -d= -f1 "$state/tags")"
assert_contains "$result" "exit=0" "a third web-only release finishes"
assert_contains "$tags" "marketplacehub-edge:manual-${rev_two:0:12}" "keeps the previous release's edge tag (N-1)"
assert_contains "$tags" "marketplacehub-edge:manual-${rev_one:0:12}" "keeps the release before it (N-2)"
assert_not_contains "$tags" "marketplacehub-edge:manual-${rev_base:0:12}" "still prunes the release before N-2"

echo "fast-deploy release note times"
assert_contains "$(cat "$state/times-at-build")" '"2026-12-25-eski": ""' "the times are recorded before the edge image is built"
mkdir -- "$repo/src/MarketplaceHub.Web/release-notes/.times.json.partial"
rev_times="$(change src/MarketplaceHub.Web/src/app.ts times)"
result="$(run_deploy "$rev_times")"
assert_contains "$result" "Release note times: not recorded." "a failing time record is one line in the log"
assert_contains "$result" "exit=0" "and never stops the deploy"
rmdir -- "$repo/src/MarketplaceHub.Web/release-notes/.times.json.partial"

echo "fast-deploy cgroup parent (owner opt-in)"
rev_cg="$(change src/MarketplaceHub.Web/src/app.ts cgroup)"
echo 'MARKETPLACEHUB_BUILD_CGROUP_PARENT=ravencia-build.slice' > "$repo/deploy/secrets/production.env"
result="$(run_deploy "$rev_cg")"
calls="$(cat "$state/calls")"
assert_contains "$calls" "-t marketplacehub-edge:manual-${rev_cg:0:12}" "the edge image is built"
assert_contains "$calls" "docker build --pull=false --cgroup-parent ravencia-build.slice" "the build gets the owner's cgroup parent"
echo 'MARKETPLACEHUB_BUILD_CGROUP_PARENT=bad value;rm' > "$repo/deploy/secrets/production.env"
result="$(run_deploy "$rev_cg")"
assert_contains "$result" "MARKETPLACEHUB_BUILD_CGROUP_PARENT holds an invalid value" "an invalid cgroup parent stops the deploy before any build"
echo x > "$repo/deploy/secrets/production.env"

echo "fast-deploy api rollover switch (OPS-006)"
echo 'MARKETPLACEHUB_API_ROLLOVER=maybe' > "$repo/deploy/secrets/production.env"
result="$(run_deploy "$rev_cg")"
assert_contains "$result" "API rollover must be true or false" "an invalid MARKETPLACEHUB_API_ROLLOVER stops the deploy"
assert_not_contains "$(cat "$state/calls")" "docker build" "it stops before any build"
echo 'MARKETPLACEHUB_API_ROLLOVER=false' > "$repo/deploy/secrets/production.env"
result="$(RAVENCIA_API_ROLLOVER=no run_deploy "$rev_cg")"
assert_contains "$result" "API rollover must be true or false" "an invalid RAVENCIA_API_ROLLOVER stops the deploy"
rev_switch="$(change src/MarketplaceHub.Web/src/app.ts switch)"
result="$(run_deploy "$rev_switch")"
assert_contains "$result" "exit=0" "MARKETPLACEHUB_API_ROLLOVER=false is a valid setting"
assert_contains "$result" "Release path: web-only." "a web-only release stays web-only with the rollover off"
echo x > "$repo/deploy/secrets/production.env"

echo "fast-deploy frontend check after caddy is recreated"
serve "$rev_switch"
rev_flaky="$(change src/MarketplaceHub.Web/src/app.ts flaky)"
result="$(FAKE_FRONTEND_FAILURES=3 RAVENCIA_FRONTEND_RETRY_SECONDS=0 run_deploy "$rev_flaky")"
curl_calls="$(cat "$state/curl-calls")"
assert_contains "$result" "exit=0" "a caddy that listens only after three tries still passes the check"
assert_contains "$result" "Frontend served after 4 attempts." "the check waited for the edge instead of giving up"
assert_not_contains "$result" "Automatic rollback" "a late caddy does not roll a good release back"
assert_contains "$curl_calls" "--resolve panel.invalid:443:127.0.0.1" "the frontend check enters the edge through loopback, not DNS"
assert_not_contains "$(grep -v -- '--resolve' "$state/curl-calls" || true)" "curl" "no edge check depends on DNS"
assert_contains "$curl_calls" "https://panel.invalid/assets/a.js" "the asset is fetched under the real site name (SNI and Host unchanged)"
assert_eq "marketplacehub-edge:manual-${rev_flaky:0:12}" "$(cat "$state/caddy.image")" "the new edge keeps serving"

serve "$rev_flaky"
rev_broken="$(change src/MarketplaceHub.Web/src/app.ts broken)"
result="$(FAKE_FRONTEND_FAILURES=always RAVENCIA_FRONTEND_WAIT_SECONDS=2 RAVENCIA_FRONTEND_RETRY_SECONDS=0.2 run_deploy "$rev_broken")"
assert_contains "$result" "Frontend root marker was not served." "a frontend that never comes up fails with the same message"
assert_contains "$result" "Frontend check gave up after" "the give-up line names the attempts"
assert_contains "$result" "Release ${rev_broken:0:12} did not start or failed verification (exit code 1)." "the release fails verification"
assert_contains "$result" "Automatic rollback: returning to ${rev_flaky:0:12}" "a release that keeps failing is rolled back as before"
assert_contains "$result" "exit=1" "the failed deploy exits non-zero"
if (( $(cat "$state/frontend-tries") > 1 )); then pass "the check retried before giving up"; else fail "the check retried before giving up"; fi
assert_eq "$rev_flaky" "$(cat "$work/deploy-logs/.last-success")" "the failed release is not recorded as verified"
# shellcheck disable=SC2016 # literal text of rollback.sh
assert_contains "$(cat "$repository_root/deploy/scripts/rollback.sh")" 'verify_stack "${MARKETPLACEHUB_SITE_ADDRESS' \
  "the rollback's own post-check is the same verify_stack (loopback, waits for caddy)"

echo "fast-deploy and the deploy lock"
serve "$rev_flaky"
exec 7>>"$work/deploy-logs/.lock"; flock 7
result="$(RAVENCIA_MANUAL_DEPLOY_LOCK_WAIT_SECONDS=1 run_deploy "$rev_broken" 7>&-)"
assert_contains "$result" "exit=75" "a manual deploy does not run beside a rollback or another deploy"
assert_contains "$result" "nothing was deployed" "and says so"
assert_eq "" "$(cat "$state/calls")" "nothing was touched"
exec 7>&-
result="$(exec 9>>"$work/deploy-logs/.lock"; flock 9; RAVENCIA_MANUAL_DEPLOY_LOCK_WAIT_SECONDS=1 run_deploy "$rev_broken")"
assert_contains "$result" "exit=0" "a deploy started by ci-entrypoint.sh does not wait for its own lock"

echo "fast-deploy falls back to the full path"
serve "$rev_three"
rev_api="$(change src/MarketplaceHub.Api/Program.cs api)"
result="$(FAKE_FAIL_APP_BUILD=1 run_deploy "$rev_api")"
assert_contains "$result" "Release scope: full (files outside the web app changed since ${rev_three:0:12})." "an API change takes the full path"
assert_contains "$result" "app build stopped by the test" "the full path builds the app image"

serve "$rev_api"
rev_web="$(change src/MarketplaceHub.Web/src/app.ts three)"
echo "changed" > "$state/compose-hash.api"
result="$(FAKE_FAIL_APP_BUILD=1 run_deploy "$rev_web")"
assert_contains "$result" "Release scope: full (api Compose configuration changed or unreadable)." \
  "a changed api Compose configuration (production.env) takes the full path"

serve "$rev_api"
echo "marketplacehub-app:manual-${rev_api:0:12}=sha256:rebuilt" >> "$state/tags"
result="$(FAKE_FAIL_APP_BUILD=1 run_deploy "$rev_web")"
assert_contains "$result" "Release scope: full (serving release unknown" "an app tag that is not the running image takes the full path"

serve "$rev_api"
result="$(FAKE_FAIL_APP_BUILD=1 RAVENCIA_DEPLOY_MODE=full run_deploy "$rev_web")"
assert_contains "$result" "Release scope: full (RAVENCIA_DEPLOY_MODE=full)." "RAVENCIA_DEPLOY_MODE=full forces the full path"

# Two worker copies are asked for and one runs: only the full path starts the other one. With both running the release stays web-only.
serve "$rev_api"
echo 'MARKETPLACEHUB_WORKER_REPLICAS=2' > "$repo/deploy/secrets/production.env"
result="$(FAKE_FAIL_APP_BUILD=1 run_deploy "$rev_web")"
assert_contains "$result" "Release scope: full (worker copies running: 1 of 2)." "a stopped worker copy takes the full path"
echo 2 > "$state/worker.copies"
result="$(run_deploy "$rev_web")"
assert_contains "$result" "Release scope: web-only." "with every worker copy running the release is web-only"
assert_contains "$result" "exit=0" "and it passes the worker check"
rm -f -- "$state/worker.copies"
echo x > "$repo/deploy/secrets/production.env"

serve "$rev_web"
result="$(FAKE_FAIL_APP_BUILD=1 run_deploy "$rev_web")"
assert_contains "$result" "Release scope: full (redeploy of the serving revision)." "a redeploy is full"

echo "fast-deploy refreshes the secrets escrow after a full release"
fast="$(cat "$repository_root/deploy/scripts/fast-deploy.sh")"
line="$(grep -E '\|\| refresh_secrets_escrow$' <<<"$fast")"
refresh_for() {
  # shellcheck disable=SC2016
  bash -c 'set -e; refresh_secrets_escrow() { echo refreshed; }; web_only="$1"; eval "$2"' _ "$1" "$line"
}
assert_eq "refreshed" "$(refresh_for false)" "a full release refreshes it"
assert_eq "" "$(refresh_for true)" "a web-only release leaves it"
assert_contains "${fast#*install-backup-timer.sh\"}" "$line" "after the units that run it are installed"
assert_contains "$(cat "$repository_root/deploy/scripts/deploy.sh")" $'\nrefresh_secrets_escrow\n' "deploy.sh refreshes it too"

finish "fast-deploy web-only"
