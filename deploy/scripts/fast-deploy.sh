#!/usr/bin/env bash
set -Eeuo pipefail

# Owner-managed deploy: validate the pulled revision in an isolated PostgreSQL
# container, test/build the web app, verify a backup, then migrate and deploy.

verify=true
disable_external_writes=false
enable_invoice_marketplace_delivery=false
while (($#)); do
  case "$1" in
    --verify) verify=true; shift ;;
    --disable-external-writes) disable_external_writes=true; shift ;;
    --enable-invoice-marketplace-delivery) enable_invoice_marketplace_delivery=true; shift ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$script_dir/../.." && pwd -P)"
environment_file="$repository_root/deploy/secrets/production.env"
base_compose="$repository_root/deploy/compose/compose.yaml"
production_compose="$repository_root/deploy/compose/compose.production.yaml"

sudo_cmd=(sudo -n)
# shellcheck source=/dev/null
source "$script_dir/lib.sh"
# A deploy from CI holds the lock already (ci-entrypoint.sh); a manual run takes it here.
lock_wait_seconds="${RAVENCIA_MANUAL_DEPLOY_LOCK_WAIT_SECONDS:-3600}"
[[ "$lock_wait_seconds" =~ ^[0-9]+$ ]] || { echo "RAVENCIA_MANUAL_DEPLOY_LOCK_WAIT_SECONDS must be a whole number." >&2; exit 2; }
take_deploy_lock "$lock_wait_seconds" "nothing was deployed."
require_secret_files

external_writes_enabled="$(read_write_switch MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED)"
if [[ "$disable_external_writes" == true ]]; then external_writes_enabled=false; fi
require_boolean MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED "$external_writes_enabled"
# Marketplace invoice delivery follows the per-connection external write switch; production.env can still force it off.
invoice_marketplace_delivery_writes_enabled="$(read_write_switch MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED)"
if [[ "$enable_invoice_marketplace_delivery" == true ]]; then invoice_marketplace_delivery_writes_enabled=true; fi
if [[ "$disable_external_writes" == true ]]; then invoice_marketplace_delivery_writes_enabled=false; fi
require_boolean MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED "$invoice_marketplace_delivery_writes_enabled"

cd "$repository_root"
if [[ -n "${DEPLOY_REVISION:-}" ]]; then
  # CI passes the exact validated commit and has already fast-forwarded to it.
  [[ "$(git rev-parse HEAD)" == "$DEPLOY_REVISION" ]] || { echo "Checked-out revision does not match DEPLOY_REVISION." >&2; exit 1; }
else
  git pull --ff-only origin main
fi
full_revision="$(git rev-parse HEAD)"
revision="${full_revision:0:12}"
app_image="marketplacehub-app:manual-$revision"
edge_image="marketplacehub-edge:manual-$revision"

# migrate_connection_env is set by require_secret_files (lib.sh).
# shellcheck disable=SC2154
compose=("${sudo_cmd[@]}" env "${migrate_connection_env[@]}" "MARKETPLACEHUB_APP_IMAGE=$app_image" "MARKETPLACEHUB_EDGE_IMAGE=$edge_image" "MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=$external_writes_enabled" "MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=$invoice_marketplace_delivery_writes_enabled" docker compose --env-file "$environment_file" -f "$base_compose" -f "$production_compose")
# Validation must never inherit the production marketplace-write setting.
# shellcheck disable=SC2154
validation_compose=("${sudo_cmd[@]}" env "${migrate_connection_env[@]}" "MARKETPLACEHUB_APP_IMAGE=$app_image" "MARKETPLACEHUB_EDGE_IMAGE=$edge_image" "MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=false" "MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=false" docker compose --profile validation --env-file "$environment_file" -f "$base_compose" -f "$production_compose")

# Resolve every production and one-shot profile before building or changing
# containers. This catches missing variables, secret files, and invalid merged
# Compose configuration before the migration/deployment boundary.
"${compose[@]}" config --quiet
"${validation_compose[@]}" config --quiet
"${compose[@]}" --profile operations config --quiet
warn_on_unbounded_connection_pool
warn_when_alerts_unconfigured

# The images serving right now become the rollback target of this release. After a web-only release api/worker run
# an older tag of the release's app image; running_release_revision (lib.sh) names the consistent app+edge pair.
running_app_image="$(running_service_image api)"
running_worker_image="$(running_service_image worker)"
previous_app_image="$running_app_image"
previous_edge_image="$(running_service_image caddy)"
running_release="$(running_release_revision)"
if [[ -n "$running_release" ]]; then
  previous_app_image="marketplacehub-app:manual-$running_release"
  previous_edge_image="marketplacehub-edge:manual-$running_release"
fi

# Web-only release (RAVENCIA_DEPLOY_MODE=auto, the default; "full" turns it off): when nothing but the web app and
# the edge image's files changed since the serving release, the app image would be the same build, so only the edge
# image is built and only caddy is recreated. api and worker keep running untouched (no restart, no migration, no
# backup: the schema and the app code are unchanged); the serving app image is also tagged manual-<this revision>,
# so app and edge stay one manual-<rev> pair for rollback.sh and the next deploy. Anything else, or any doubt
# (unknown serving release, a manual run, a write-setting override, an api/worker Compose configuration that
# changed, e.g. production.env), takes the full path below. A redeploy of the serving revision is always full.
# shellcheck source=/dev/null
source "$script_dir/release-scope.sh"
# shellcheck source=/dev/null
source "$script_dir/api-rollover.sh"
deploy_mode="${RAVENCIA_DEPLOY_MODE:-auto}"
[[ "$deploy_mode" =~ ^(auto|full)$ ]] || { echo "RAVENCIA_DEPLOY_MODE must be auto or full (got '$deploy_mode')." >&2; exit 1; }
# OPS-006: a full release replaces the api without a gap (api-rollover.sh, release_up). RAVENCIA_API_ROLLOVER (a manual
# run), else production.env's MARKETPLACEHUB_API_ROLLOVER, else true; false is the release before it (one Compose call
# that stops api, worker and caddy and then starts them again).
api_rollover_enabled="${RAVENCIA_API_ROLLOVER:-$(read_env_or MARKETPLACEHUB_API_ROLLOVER true)}"
[[ "$api_rollover_enabled" =~ ^(true|false)$ ]] || { echo "API rollover must be true or false (RAVENCIA_API_ROLLOVER or production.env MARKETPLACEHUB_API_ROLLOVER; got '$api_rollover_enabled')." >&2; exit 1; }
# Compose's config hash of api/worker as they would be created now, with the image they run, must equal the hash
# label of the running container: then a full deploy would change nothing for them but the image tag.
app_service_config_unchanged() {
  local service="$1" running_image="$2" label computed
  label="$(running_service_config_hash "$service")"
  computed="$("${sudo_cmd[@]}" env "MARKETPLACEHUB_APP_IMAGE=$running_image" "MARKETPLACEHUB_EDGE_IMAGE=$edge_image" "MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED=$external_writes_enabled" "MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED=$invoice_marketplace_delivery_writes_enabled" docker compose --env-file "$environment_file" -f "$base_compose" -f "$production_compose" config --hash "$service" 2>/dev/null \
    | awk -v service="$service" '$1 == service { print $2 }')" || computed=""
  [[ -n "$label" && "$label" == "$computed" ]]
}
web_only=false
web_only_decision() {
  local running_full copies wanted
  [[ "$deploy_mode" == auto ]] || { echo "full (RAVENCIA_DEPLOY_MODE=$deploy_mode)"; return; }
  [[ -n "${DEPLOY_REVISION:-}" ]] || { echo "full (manual run)"; return; }
  [[ "$disable_external_writes" == false && "$enable_invoice_marketplace_delivery" == false ]] || { echo "full (write settings overridden)"; return; }
  [[ -n "$running_release" ]] || { echo "full (serving release unknown: api=${running_app_image:-none}, caddy=${previous_edge_image:-none})"; return; }
  running_full="$(git rev-parse --verify --quiet "$running_release^{commit}")" || { echo "full ($running_release not in the local history)"; return; }
  [[ "$running_full" != "$full_revision" ]] || { echo "full (redeploy of the serving revision)"; return; }
  web_only_change "$running_full" "$full_revision" || { echo "full (files outside the web app changed since $running_release)"; return; }
  app_service_config_unchanged api "$running_app_image" || { echo "full (api Compose configuration changed or unreadable)"; return; }
  app_service_config_unchanged worker "$running_worker_image" || { echo "full (worker Compose configuration changed or unreadable)"; return; }
  # A web-only release starts no worker, so with a stopped copy its check (wait_for_worker_health) would fail and roll a good web back.
  wanted="$(wanted_worker_copies)"
  copies="$(running_service_containers worker | grep -c . || true)"
  (( copies >= wanted )) || { echo "full (worker copies running: $copies of $wanted)"; return; }
  echo "web-only"
}
deploy_decision="$(web_only_decision)"
[[ "$deploy_decision" != web-only ]] || web_only=true
echo "Release scope: $deploy_decision."

# Builds share this host with PostgreSQL, the API and the worker (audit OPS-007). nice and ionice lower the priority of
# the docker client only: dockerd runs the build steps, so the lever that really bounds them is the cgroup their RUN steps
# start in. That one is the owner's opt-in and changes nothing until set: MARKETPLACEHUB_BUILD_CGROUP_PARENT in
# production.env (docs/CI-CD-DEPLOY.md "Derleme önceliği") becomes docker build --cgroup-parent.
build_cgroup_parent="$(read_env_or MARKETPLACEHUB_BUILD_CGROUP_PARENT '')"
[[ -z "$build_cgroup_parent" || "$build_cgroup_parent" =~ ^[A-Za-z0-9_.:/@-]+$ ]] || { echo "MARKETPLACEHUB_BUILD_CGROUP_PARENT holds an invalid value." >&2; exit 1; }
low_priority=()
if command -v nice >/dev/null 2>&1; then low_priority+=(nice -n 10); fi
if command -v ionice >/dev/null 2>&1; then low_priority+=(ionice -c 2 -n 7); fi
cgroup_args=()
[[ -z "$build_cgroup_parent" ]] || cgroup_args=(--cgroup-parent "$build_cgroup_parent")
build_image() { sudo -n "${low_priority[@]}" docker build --pull=false "${cgroup_args[@]}" "$@"; }

if [[ "$web_only" == true ]]; then
  # Same image, one more tag: api/worker containers are not touched.
  sudo -n docker tag "$previous_app_image" "$app_image"
else
  build_image -t "$app_image" -f Dockerfile .
fi
# The time beside each note in "Sürüm Notları": recorded here, because the image build has no git. Never stops a deploy.
timeout -k 5 20 bash "$repository_root/deploy/scripts/release-note-times.sh" || echo "Release note times: not recorded."
build_image -t "$edge_image" -f deploy/caddy/Dockerfile.production .

if [[ -n "${DEPLOY_REVISION:-}" ]]; then
  # The Validate workflow already ran the same tests against this exact commit
  # on PostgreSQL 18.7, so only manual runs repeat them in the isolated stack.
  echo "Skipping isolated test run: Validate already passed for $DEPLOY_REVISION."
else
  validation_cleanup_needed=true
  cleanup_validation() {
    if [[ "$validation_cleanup_needed" == true ]]; then
      "${validation_compose[@]}" rm --stop --force --volumes validation-postgres >/dev/null 2>&1 || true
    fi
  }
  trap cleanup_validation EXIT
  "${validation_compose[@]}" run --build --rm validation-tests
  "${validation_compose[@]}" rm --stop --force --volumes validation-postgres >/dev/null
  validation_cleanup_needed=false
  trap - EXIT
fi

# Keep one day of layer cache so the next deploy only rebuilds what changed
# (several deploys a day kept a week of cache at ~90 GB). Fall back to dropping
# all builder cache when the disk is getting tight, so an otherwise successful
# build cannot leave too little space for the backup. Untagged (dangling) images
# left by rebuilt tags go too.
free_kib="$(df --output=avail -k / | tail -n 1 | tr -d ' ')"
if (( free_kib < 15000000 )); then
  sudo -n docker builder prune --all --force
else
  sudo -n docker builder prune --all --force --filter until=24h
fi
sudo -n docker image prune --force >/dev/null

# A fresh set (BACKUP_FORCE=true inside run_verified_backup), never the one taken
# earlier today: a broken migration must not cost the hours since that set.
# A web-only release runs no migration and leaves the database to the scheduled sets.
if [[ "$web_only" == false ]]; then
  run_verified_backup
  # Install/refresh the backup, restore-drill, health-watch and alert units
  # (deploy/scripts is outside the web-only paths, so a web-only release has nothing new here).
  bash "$repository_root/deploy/scripts/install-backup-timer.sh"
fi

# Migration rehearsal: CI only migrates an empty database, so a data-repair
# migration would otherwise meet real rows for the first time in production. The
# new image's migrate runs first against a disposable restore of the backup set
# taken above (deploy/backup/restore-drill.sh --migration-only, isolated network
# and volumes). It costs a full pg_restore plus the migration (minutes), so it
# stays off the common path:
#   auto (default)  only when what migrate runs changed since the running release
#                   (or that release is unknown): the migrations folder, or one of
#                   the C# data repairs that run after it. Their files are listed in
#                   Persistence/DatabaseMigrator.paths.txt, which a test keeps equal
#                   to what the compiled command calls (DeployDataPathsArchitectureTests);
#   always / never  regardless. RAVENCIA_MIGRATION_REHEARSAL, else production.env's
#                   MARKETPLACEHUB_MIGRATION_REHEARSAL, else auto.
# A failed or timed-out rehearsal (RAVENCIA_MIGRATION_REHEARSAL_TIMEOUT_SECONDS,
# default 1200) stops the deploy before production is touched. When the root disk
# is above 80% (the restore needs a second copy of the database) or its use cannot
# be read, auto and always both stop the deploy if one of them changed (or the
# running release is unknown); an "always" rehearsal with nothing changed is only
# skipped with a warning.
# A data repair that fails does not fail migrate (DatabaseMigrator logs a warning, the old values stay), so it does not
# fail the rehearsal either: it is named in a ::warning::, and neither auto nor always stops for it. Production behaves
# the same as without the rehearsal, and stopping would also hold back the release that fixes the repair.
migration_rehearsal="${RAVENCIA_MIGRATION_REHEARSAL:-$(read_env_or MARKETPLACEHUB_MIGRATION_REHEARSAL auto)}"
rehearsal_timeout="${RAVENCIA_MIGRATION_REHEARSAL_TIMEOUT_SECONDS:-1200}"
[[ "$migration_rehearsal" =~ ^(auto|always|never)$ ]] || { echo "Migration rehearsal must be auto, always or never (got '$migration_rehearsal')." >&2; exit 1; }
[[ "$rehearsal_timeout" =~ ^[1-9][0-9]*$ ]] || { echo "RAVENCIA_MIGRATION_REHEARSAL_TIMEOUT_SECONDS must be a positive integer." >&2; exit 1; }
rehearse=false
# true when a migration or a data repair changed since the running release, or that release is unknown
migrations_changed=false
# A web-only release keeps the serving app image, so there is no migration to rehearse.
[[ "$web_only" == false ]] || migration_rehearsal=web-only
case "$migration_rehearsal" in
  never) echo "Migration rehearsal skipped (never)." ;;
  web-only) echo "Migration rehearsal skipped: web-only release." ;;
  auto|always)
    running_revision=""
    [[ "$previous_app_image" != marketplacehub-app:manual-* ]] || running_revision="${previous_app_image##*:manual-}"
    # The data repairs of the release being deployed (a repair added or dropped changes DatabaseMigrator.cs, which is listed).
    repair_list="$(data_repair_files "$full_revision")" || repair_list=""
    mapfile -t repair_paths <<<"$repair_list"
    if [[ -z "$running_revision" ]] || ! running_full="$(git rev-parse --verify --quiet "$running_revision^{commit}")"; then
      echo "Migration rehearsal: the running release is unknown (${previous_app_image:-none}); rehearsing."
      migrations_changed=true
    elif ! git diff --quiet "$running_full" "$full_revision" -- src/MarketplaceHub.Infrastructure/Persistence/Migrations; then
      echo "Migration rehearsal: migrations changed since $running_revision; rehearsing."
      migrations_changed=true
    elif [[ -z "$repair_list" ]]; then
      echo "Migration rehearsal: the list of data repairs (DatabaseMigrator.paths.txt) could not be read; rehearsing."
      migrations_changed=true
    elif ! git diff --quiet "$running_full" "$full_revision" -- "${repair_paths[@]}"; then
      echo "Migration rehearsal: the data repairs that run with the migrations changed since $running_revision; rehearsing."
      migrations_changed=true
    elif [[ "$migration_rehearsal" == always ]]; then
      echo "Migration rehearsal: no migration or data repair changed since $running_revision; rehearsing anyway (always)."
    else
      echo "Migration rehearsal skipped: no migration or data repair changed since $running_revision."
    fi
    [[ "$migrations_changed" == false && "$migration_rehearsal" == auto ]] || rehearse=true
    ;;
esac
# verified_backup_set is assigned by run_verified_backup (lib.sh).
# shellcheck disable=SC2154
if [[ "$rehearse" == true ]]; then
  root_disk_percent="$(df --output=pcent / | tail -n 1 | tr -dc '0-9')"
  if (( ${root_disk_percent:-100} > 80 )); then
    if [[ "$migrations_changed" == true ]]; then
      # Changed migrations or repairs would meet real rows for the first time in production: stop instead.
      echo "Migration rehearsal is needed (a migration or data repair changed, or the running release is unknown) but the root disk is ${root_disk_percent:-?}% full and the restore needs a second database copy; production was not migrated. Free disk space, or deploy by hand with RAVENCIA_MIGRATION_REHEARSAL=never after checking the migration." >&2
      exit 1
    fi
    echo "::warning::Migration rehearsal skipped: the root disk is ${root_disk_percent:-?}% full and the restore needs a second database copy."
  else
    app_image_id="$(sudo -n docker image inspect --format '{{.Id}}' "$app_image")"
    echo "Migration rehearsal: backup set $verified_backup_set, image $app_image_id, up to ${rehearsal_timeout}s."
    rehearsal_status=0
    rehearsal_log="$(mktemp)"
    timeout --kill-after=120 "$rehearsal_timeout" "${sudo_cmd[@]}" bash "$repository_root/deploy/backup/restore-drill.sh" --migration-only \
      "$verified_backup_set" "$app_image_id" "$repository_root/deploy/secrets" marketplacehub_backup_staging 2>&1 | tee "$rehearsal_log" || rehearsal_status="${PIPESTATUS[0]}"
    failed_repairs="$(grep -oE '[A-Z][A-Za-z ]+ were not (recomputed|refreshed|filled)' "$rehearsal_log" | sort -u)" || failed_repairs=""
    rm -f -- "$rehearsal_log"
    while IFS= read -r failed_repair; do
      [[ -z "$failed_repair" ]] || echo "::warning::Migration rehearsal: a data repair failed on the restored copy: $failed_repair. Production will most likely skip it too and keep the old values; see the exception above."
    done <<<"$failed_repairs"
    if (( rehearsal_status == 124 || rehearsal_status == 137 )); then
      echo "Migration rehearsal did not finish within ${rehearsal_timeout}s; production was not migrated. The migration is likely to run that long in production too: plan a window, then deploy by hand with RAVENCIA_MIGRATION_REHEARSAL=never (or raise the timeout)." >&2
      exit 1
    elif (( rehearsal_status != 0 )); then
      echo "Migration rehearsal failed against the restored copy of $verified_backup_set (exit code $rehearsal_status); production was not migrated." >&2
      exit 1
    fi
  fi
fi

# Keep the currently serving API/worker/edge alive until the new database
# migration has completed successfully. Compose's depends_on condition also
# protects a fresh stack, but starting the one-shot migration separately makes
# the failure boundary explicit and avoids replacing healthy application
# containers with a stack that can never become ready.
if [[ "$web_only" == false ]]; then
  "${compose[@]}" up -d --no-build postgres migrate
  migrate_id="$("${compose[@]}" ps -q migrate)"
  [[ -n "$migrate_id" ]] || { echo "Migration container was not created." >&2; exit 1; }
  # A data migration can legitimately run for minutes; each statement is bounded by
  # the migrate command's own statement_timeout (20 min) and lock_timeout (15 s,
  # retried), so the wait here is only the outer bound. On timeout the container is
  # stopped: its open transaction rolls back and the old stack keeps serving the
  # schema of the last completed migration.
  migration_timeout="${RAVENCIA_MIGRATION_TIMEOUT_SECONDS:-1800}"
  [[ "$migration_timeout" =~ ^[1-9][0-9]*$ ]] || { echo "RAVENCIA_MIGRATION_TIMEOUT_SECONDS must be a positive integer." >&2; exit 1; }
  echo "Waiting up to ${migration_timeout}s for the database migration."
  migration_started="$(date +%s)"
  migration_exit_code=""
  wait_status=0
  migration_exit_code="$(timeout "$migration_timeout" sudo -n docker wait "$migrate_id")" || wait_status=$?
  migration_seconds="$(( $(date +%s) - migration_started ))"
  if (( wait_status == 124 )); then
    echo "Database migration did not finish within ${migration_timeout}s; stopping the migrate container (the old stack keeps serving)." >&2
    sudo -n docker stop --time 30 "$migrate_id" >/dev/null || true
    sudo -n docker logs --tail 40 "$migrate_id" >&2 || true
    exit 1
  fi
  [[ "$wait_status" == "0" && "$migration_exit_code" == "0" ]] || {
    migration_status="$(sudo -n docker inspect --format '{{.State.Status}}' "$migrate_id" 2>/dev/null || echo unknown)"
    echo "Database migration did not complete successfully: state=$migration_status exit_code=${migration_exit_code:-unknown} after ${migration_seconds}s." >&2
    sudo -n docker logs --tail 40 "$migrate_id" >&2 || true
    exit 1
  }
  echo "Database migration completed in ${migration_seconds}s."
fi

# Automatic rollback (RAVENCIA_AUTO_ROLLBACK, default true): when the new release
# does not start or fails verify_stack, the previous release's images are run
# again through rollback.sh -- but only when that is a pure code rollback:
#   - the previous release is a kept manual-<rev> app+edge pair of the same revision,
#     older than this one;
#   - no file under the migrations folder changed between it and this revision
#     (old code against a newer schema is a manual decision, RUNBOOK-GERI-ALMA.md);
#   - the deploy ran with production.env's write settings (rollback.sh reads those).
# rollback.sh skips its own backup: the verified set above is minutes old and the
# schema did not change. It also holds this revision from automatic redeploys.
auto_rollback="${RAVENCIA_AUTO_ROLLBACK:-true}"
rollback_target=""
attempt_automatic_rollback() {
  local previous_full
  if [[ "$auto_rollback" != true ]]; then
    echo "Automatic rollback is disabled (RAVENCIA_AUTO_ROLLBACK=$auto_rollback)." >&2
    return 1
  fi
  if [[ "$disable_external_writes" == true || "$enable_invoice_marketplace_delivery" == true ]]; then
    echo "Automatic rollback skipped: this deploy overrode the write settings, which rollback.sh would not keep." >&2
    return 1
  fi
  if [[ "$previous_app_image" != marketplacehub-app:manual-* || "$previous_edge_image" != marketplacehub-edge:manual-* ]]; then
    echo "Automatic rollback skipped: no previous manual-* release was running (api=${previous_app_image:-none}, caddy=${previous_edge_image:-none})." >&2
    return 1
  fi
  rollback_target="${previous_app_image##*:manual-}"
  if [[ ! "$rollback_target" =~ ^[0-9a-f]{12}$ || "${previous_edge_image##*:manual-}" != "$rollback_target" ]]; then
    echo "Automatic rollback skipped: previous app and edge images are not one release ($previous_app_image, $previous_edge_image)." >&2
    return 1
  fi
  if [[ "$rollback_target" == "$revision" ]]; then
    echo "Automatic rollback skipped: the failed release is the one that was already running (redeploy)." >&2
    return 1
  fi
  previous_full="$(git rev-parse --verify --quiet "$rollback_target^{commit}")" || {
    echo "Automatic rollback skipped: revision $rollback_target is not in the local history." >&2
    return 1
  }
  if ! git diff --quiet "$previous_full" "$full_revision" -- src/MarketplaceHub.Infrastructure/Persistence/Migrations; then
    echo "Automatic rollback skipped: migrations changed between $rollback_target and $revision; follow docs/RUNBOOK-GERI-ALMA.md." >&2
    return 1
  fi
  echo "Automatic rollback: returning to $rollback_target (code only; no migration changed)." >&2
  rollback_attempted=true
  bash "$script_dir/rollback.sh" "$rollback_target" --skip-backup
}
rollback_attempted=false

site_address="${MARKETPLACEHUB_SITE_ADDRESS:-https://panel.ravencia.com}"
release_status=0
# web-only: caddy alone. rollover (OPS-006): the new api next to the old one, which stops once the new one is healthy,
# then worker and caddy in calls of their own; a new api that never gets healthy fails the release with the old release
# still serving. stop-start: MARKETPLACEHUB_API_ROLLOVER=false. See release_up in api-rollover.sh.
release_path=stop-start
if [[ "$web_only" == true ]]; then
  release_path=web-only
elif [[ "$api_rollover_enabled" == true ]]; then
  release_path=rollover
fi
echo "Release path: $release_path."
release_up "$release_path" "$app_image" || release_status=$?
if (( release_status == 0 )) && [[ "$verify" == true ]]; then
  verify_stack "$site_address" || release_status=$?
fi
if (( release_status != 0 )); then
  echo "Release $revision did not start or failed verification (exit code $release_status)." >&2
  if attempt_automatic_rollback; then
    "$script_dir/send-alert.sh" "Yeni sürüm açılamadı, önceki sürüme dönüldü. Panel şimdi önceki sürümle ($rollback_target) çalışıyor. Açılamayan sürüm ($revision) kendiliğinden yeniden denenmez; düzeltilmiş yeni bir sürüm yayınlaman gerekiyor. Kayıtlar sunucuda ~/deploy-logs/ klasöründe." \
      || echo "Rollback alert could not be sent." >&2
    echo "Deploy failed; the previous release $rollback_target is serving again." >&2
  elif [[ "$rollback_attempted" == true ]]; then
    "$script_dir/send-alert.sh" "ACİL: yeni sürüm açılamadı, önceki sürüme de dönülemedi. Panel şu an çalışmıyor olabilir. Açılamayan sürüm $revision, dönülmek istenen sürüm $rollback_target. Hemen docs/RUNBOOK-GERI-ALMA.md belgesindeki adımları izle; kayıtlar sunucuda ~/deploy-logs/ klasöründe." \
      || echo "Failure alert could not be sent." >&2
    echo "Deploy failed and the automatic rollback to $rollback_target failed; see docs/RUNBOOK-GERI-ALMA.md." >&2
  else
    "$script_dir/send-alert.sh" "Yeni sürüm açılamadı ve önceki sürüme kendiliğinden dönülmedi. Açılamayan sürüm: $revision. Paneli açıp çalıştığına bak, sonra docs/RUNBOOK-GERI-ALMA.md belgesindeki adımları izle; kayıtlar sunucuda ~/deploy-logs/ klasöründe." \
      || echo "Failure alert could not be sent." >&2
    echo "Deploy failed and the stack was left as it is; see docs/RUNBOOK-GERI-ALMA.md." >&2
  fi
  exit 1
fi
release_kind=deploy
[[ "$web_only" == false ]] || release_kind=deploy-web
record_release "$release_kind" "$full_revision" "$app_image" "$edge_image"
record_last_success "$full_revision"

# Keep this release, the one it replaced (N-1, for deploy/scripts/rollback.sh) and the one before it (N-2: the last three
# entries of releases.tsv, audit OPS-007); remove older manual-* tags. Docker refuses removal while a container still
# references an image, so active containers stay recoverable.
# The tags api/worker containers were created from are kept too (after a web-only release they still name them).
mapfile -t recent_images < <(recent_release_images 3)
prune_manual_images_except "$app_image" "$edge_image" "$previous_app_image" "$previous_edge_image" "$running_app_image" "$running_worker_image" "${recent_images[@]}"
if [[ "$previous_app_image" == marketplacehub-app:manual-* && "$previous_app_image" != "$app_image" ]]; then
  echo "Rollback target kept: $previous_app_image / $previous_edge_image (deploy/scripts/rollback.sh ${previous_app_image##*:manual-})"
fi

# The secrets escrow's file list and fingerprint come with the release (an installed APNs key joined them): made anew now, where the
# owner switched it on, instead of alerting until its daily timer. Only warns. A web-only release changes none of its scripts.
[[ "$web_only" == true ]] || refresh_secrets_escrow

# The panel's alert e-mail settings to the host files (or the host file into an empty panel). Never fails the deploy.
"${sudo_cmd[@]}" bash /usr/local/lib/ravencia/deploy/scripts/alert-settings-sync.sh \
  || echo "::warning::Alert e-mail settings could not be synchronised with the panel." >&2

echo "Fast deploy completed: $revision"
