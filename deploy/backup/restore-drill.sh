#!/usr/bin/env bash
set -Eeuo pipefail

# Already root (the restore-drill unit runs with NoNewPrivileges, where sudo cannot be used): run the commands directly.
if (( EUID == 0 )); then
  sudo() { "$@"; }
fi

usage() {
  echo "usage: restore-drill.sh [--escrow ESCROW.tar.age AGE_IDENTITY_FILE] [--migration-only] BACKUP_SET APP_IMAGE [SECRETS_ROOT] [BACKUP_VOLUME]" >&2
  echo "       restore-drill.sh --keep-open BACKUP_SET APP_IMAGE [SECRETS_ROOT] [BACKUP_VOLUME] | --discard BACKUP_SET" >&2
  echo "       restore-drill.sh --pitr '<time with offset>' | latest" >&2
  exit 2
}

# --migration-only: the deploy-time rehearsal (fast-deploy.sh). Restores the
# database only, runs APP_IMAGE's migrate against it and stops there: no private
# volumes, API or Worker. Its resources use their own name prefix, so it never
# collides with a monthly drill of the same backup set.
migration_only=false
# --pitr <time>|latest: point-in-time drill from the WAL archive (restore-drill-pitr.sh, VERITABANI-DAGITIM-8).
if [[ "${1:-}" == --pitr ]]; then
  exec bash "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)/restore-drill-pitr.sh" "${@:2}"
fi
# --keep-open: the set stays open beside production for one workspace's recovery (extract-tenant.sh): database (migrated to
# APP_IMAGE's schema) and private volumes only, no API or Worker, on a network without a way out. --discard removes it.
keep_open=false
kept=false
if [[ "${1:-}" == --keep-open || "${1:-}" == --discard ]]; then
  [[ $# -ge 2 && "$2" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] || usage
  if [[ "$1" == --discard ]]; then
    [[ $# -eq 2 ]] || usage
    opened="marketplacehub_recover_${2,,}"
    sudo docker container inspect "${opened}_db" >/dev/null 2>&1 || { echo "The backup set is not open: $2" >&2; exit 1; }
    sudo docker rm -f "${opened}_db" >/dev/null
    sudo docker volume rm "${opened}_private" "${opened}_db_data" >/dev/null
    sudo docker network rm "${opened}_network" >/dev/null
    echo "The opened backup set $2 was removed."
    exit 0
  fi
  keep_open=true
  shift
fi
# --escrow <file> <identity>: boot from the secrets escrow instead of the live secret files (VERITABANI-DAGITIM-9), the
# way a new server would after the old one is lost. The escrow (ravencia-secrets.tar.age, from a Drive copy's
# <set>/extra/escrow/) is decrypted with the owner's age PRIVATE key inside the app image; the key belongs on this machine
# only for the drill (tmpfs, or the owner's computer). A fresh database password is made, as on a new server.
escrow_file=""
escrow_identity=""
escrow_root=""
if [[ "${1:-}" == --escrow ]]; then
  [[ $# -ge 3 ]] || usage
  escrow_file="$2"
  escrow_identity="$3"
  shift 3
  [[ -s "$escrow_file" && -s "$escrow_identity" ]] || { echo "Escrow file or age identity file is missing." >&2; exit 1; }
fi
if [[ "${1:-}" == --migration-only ]]; then
  migration_only=true
  shift
fi

[[ $# -ge 2 && $# -le 4 ]] || usage
backup_set="$1"
app_image="$2"
secrets_root="${3:-deploy/secrets}"
backup_volume="${4:-marketplacehub_backup_staging}"
postgres_image="postgres:18.7@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328"

[[ "$backup_set" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] || { echo "Backup set must be a UTC timestamp directory name." >&2; exit 1; }
# name@sha256:<digest> for registry images, or the local image ID sha256:<id>
# (what the monthly drill passes for the locally built manual-* release).
[[ "$app_image" =~ ^[A-Za-z0-9._:/-]+@sha256:[0-9a-f]{64}$ || "$app_image" =~ ^sha256:[0-9a-f]{64}$ ]] || { echo "Application image must be immutable: name@sha256:<digest> or sha256:<image id>." >&2; exit 1; }
if [[ -n "$escrow_file" ]]; then
  escrow_root="$(mktemp -d)"
  trap 'rm -rf -- "$escrow_root"' EXIT
  chmod 0700 "$escrow_root"
  escrow_file="$(cd -- "$(dirname -- "$escrow_file")" && pwd -P)/${escrow_file##*/}"
  escrow_identity="$(cd -- "$(dirname -- "$escrow_identity")" && pwd -P)/${escrow_identity##*/}"
  # The escrow file is read by the calling user on purpose; only docker needs sudo. Decrypted twice, as a stream (the names, then the
  # three files the drill needs): the plain archive, with production.env and the APNs key, is never written to disk.
  decrypt_escrow() {
    # shellcheck disable=SC2024
    sudo docker run --rm -i --network none --entrypoint age -v "$escrow_identity:/run/age-identity:ro" "$app_image" \
      --decrypt --identity /run/age-identity < "$escrow_file"
  }
  escrow_names="$(decrypt_escrow | tar -tf -)"
  decrypt_escrow | tar -x -C "$escrow_root" -- credential_key.txt dp_certificate.pfx dp_certificate_password.txt
  # Optional, and never handed to the drill's stack, which must not reach a phone: only said, so nobody finds out on the new server.
  if grep -qx apns_key.txt <<<"$escrow_names"; then
    echo "Restore drill: the escrow holds the APNs key of the phone notifications (apns_key.txt); the drill does not use it."
  else
    echo "Restore drill: the escrow holds no APNs key (apns_key.txt); a server restored from it sends no phone notifications until deploy/scripts/install-apns-key.sh installs one."
  fi
  escrow_password="$(openssl rand -hex 24)"
  printf '%s' "$escrow_password" > "$escrow_root/postgres_password.txt"
  printf 'Host=postgres;Port=5432;Database=marketplacehub;Username=marketplacehub;Password=%s;Maximum Pool Size=25;Timeout=15;Command Timeout=120' \
    "$escrow_password" > "$escrow_root/app_db_connection.txt"
  unset escrow_password
  secrets_root="$escrow_root"
  echo "Restore drill: secrets come from the escrow $escrow_file, not from the live files."
fi
[[ -d "$secrets_root" ]] || { echo "Secrets root does not exist: $secrets_root" >&2; exit 1; }
secrets_root="$(cd -- "$secrets_root" && pwd -P)"
for secret in postgres_password.txt app_db_connection.txt credential_key.txt dp_certificate.pfx dp_certificate_password.txt; do
  [[ -s "$secrets_root/$secret" ]] || { echo "Required restore smoke secret is missing: $secrets_root/$secret" >&2; exit 1; }
done

suffix="$(printf '%s' "$backup_set" | tr '[:upper:]' '[:lower:]')"
if [[ "$migration_only" == true ]]; then
  resource_prefix="marketplacehub_rehearsal_${suffix}"
elif [[ "$keep_open" == true ]]; then
  resource_prefix="marketplacehub_recover_${suffix}"
else
  resource_prefix="marketplacehub_restore_${suffix}"
fi
db_container="${resource_prefix}_db"
migrate_container="${resource_prefix}_migrate"
api_container="${resource_prefix}_api"
worker_container="${resource_prefix}_worker"
secrets_container="${resource_prefix}_secrets"
network="${resource_prefix}_network"
db_volume="${resource_prefix}_db_data"
private_volume="${resource_prefix}_private"
temporary_root="$(mktemp -d)"
password_file="$temporary_root/postgres_password.txt"
connection_file="$temporary_root/app_db_connection.txt"
credential_key_file="$temporary_root/credential_key.txt"
certificate_file="$temporary_root/dp_certificate.pfx"
certificate_password_file="$temporary_root/dp_certificate_password.txt"
started_at="$(date -u +%s)"

cleanup() {
  if [[ "$kept" == true ]]; then
    sudo docker rm -f "$migrate_container" >/dev/null 2>&1 || true
    rm -rf -- "$temporary_root" ${escrow_root:+"$escrow_root"}
    return
  fi
  sudo docker rm -f "$worker_container" "$api_container" "$secrets_container" "$migrate_container" "$db_container" >/dev/null 2>&1 || true
  sudo docker volume rm "$private_volume" "$db_volume" >/dev/null 2>&1 || true
  sudo docker network rm "$network" >/dev/null 2>&1 || true
  rm -rf -- "$temporary_root"
  if [[ -n "$escrow_root" ]]; then rm -rf -- "$escrow_root"; fi
}
# One that stands open already (--keep-open) is not this run's to remove: until these checks passed only its own files are.
trap 'rm -rf -- "$temporary_root" ${escrow_root:+"$escrow_root"}' EXIT
for container in "$db_container" "$migrate_container" "$api_container" "$worker_container"; do
  ! sudo docker container inspect "$container" >/dev/null 2>&1 || { echo "Restore drill container already exists: $container" >&2; exit 1; }
done
for volume in "$db_volume" "$private_volume"; do
  ! sudo docker volume inspect "$volume" >/dev/null 2>&1 || { echo "Restore drill volume already exists: $volume" >&2; exit 1; }
done
! sudo docker network inspect "$network" >/dev/null 2>&1 || { echo "Restore drill network already exists: $network" >&2; exit 1; }
trap cleanup EXIT
# A caller's timeout (fast-deploy.sh) sends TERM: exit through the EXIT trap so
# the disposable containers, volumes and network are still removed.
trap 'exit 143' TERM INT

sudo docker volume inspect "$backup_volume" >/dev/null

umask 077
cp -- "$secrets_root/postgres_password.txt" "$password_file"
# The isolated database knows only the marketplacehub superuser (password postgres_password.txt), while production's
# app_db_connection.txt may log in as marketplacehub_app (docs/RUNBOOK-GERI-ALMA.md section 7). Same host, database and
# options, superuser login: before the owner's switch the file already names marketplacehub with that password.
connection_source="$(<"$secrets_root/app_db_connection.txt")"
postgres_password="$(<"$password_file")"
connection=""
IFS=';' read -r -a connection_parts <<<"$connection_source"
for part in "${connection_parts[@]}"; do
  case "$part" in
    Username=*) part="Username=marketplacehub" ;;
    Password=*) part="Password=$postgres_password" ;;
  esac
  connection+="${connection:+;}$part"
done
printf '%s' "$connection" > "$connection_file"
# Live runs the application as marketplacehub_app and migrates as marketplacehub_owner once the owner has switched the
# secrets (install-app-db-roles.sh, docs/RUNBOOK-GERI-ALMA.md section 7): the same two conditions as lib.sh
# resolve_migrate_connection. Then the drill sets the roles up in its own database right after the restore and migrates and
# serves with them, so a migration that needs more than the owner role may do fails here and not on live. Before the switch
# (or when the escrow stands in for the secrets) it keeps the old way, everything as the superuser, which is what live does then.
roles_mode=false
if [[ -s "$secrets_root/migrate_db_connection.txt" || "$connection_source" =~ (^|;)Username=marketplacehub_app(;|$) ]]; then
  roles_mode=true
fi
unset connection_source postgres_password connection connection_parts
# The disposable internal server may advertise GSS encryption although the chiseled app image intentionally
# does not carry Kerberos libraries. Authentication remains SCRAM; only optional GSS transport negotiation is disabled.
printf ';GSS Encryption Mode=Disable' >> "$connection_file"
cp -- "$secrets_root/credential_key.txt" "$credential_key_file"
cp -- "$secrets_root/dp_certificate.pfx" "$certificate_file"
cp -- "$secrets_root/dp_certificate_password.txt" "$certificate_password_file"
# The temporary directory remains 0700; only these bind-mounted copies need to be readable by the non-root app user.
chmod 0444 "$password_file" "$connection_file" "$credential_key_file" "$certificate_file" "$certificate_password_file"

sudo docker network create --internal "$network" >/dev/null
sudo docker volume create "$db_volume" >/dev/null
sudo docker volume create "$private_volume" >/dev/null
echo "Restore drill: isolated resources created."

sudo docker run -d --name "$db_container" --network "$network" --network-alias postgres \
  -e POSTGRES_DB=marketplacehub \
  -e POSTGRES_USER=marketplacehub \
  -e POSTGRES_PASSWORD_FILE=/run/secrets/postgres_password \
  -v "$password_file:/run/secrets/postgres_password:ro" \
  -v "$db_volume:/var/lib/postgresql" \
  "$postgres_image" >/dev/null

# The image first runs initdb under a socket-only bootstrap server and then restarts the real one, so a socket
# pg_isready can pass while the server is about to stop (a deploy's rehearsal psql failed that way). Wait, bounded, until
# the final server answers over TCP (the bootstrap one never listens there) and runs a query on the target database.
db_ready_timeout="${RAVENCIA_DRILL_DB_READY_TIMEOUT_SECONDS:-120}"
[[ "$db_ready_timeout" =~ ^[1-9][0-9]*$ ]] || { echo "RAVENCIA_DRILL_DB_READY_TIMEOUT_SECONDS must be a positive integer." >&2; exit 1; }
db_ready_deadline=$(( $(date -u +%s) + db_ready_timeout ))
# The single-quoted command is expanded inside the container.
# shellcheck disable=SC2016
until sudo docker exec "$db_container" sh -ceu 'pg_isready -q -h 127.0.0.1 -U marketplacehub -d marketplacehub
    test "$(PGPASSWORD="$(cat /run/secrets/postgres_password)" psql -X -h 127.0.0.1 -U marketplacehub -d marketplacehub -Atc "select 1")" = 1' \
    >/dev/null 2>&1; do
  if (( $(date -u +%s) >= db_ready_deadline )); then
    echo "Restore drill: isolated PostgreSQL $db_container did not accept a query on marketplacehub within ${db_ready_timeout}s." >&2
    sudo docker logs --tail 40 "$db_container" >&2 || true
    exit 1
  fi
  sleep 1
done
# The dump carries GRANTs and default privileges for roles that live in the cluster, not in the dump (the app roles of
# docs/RUNBOOK-GERI-ALMA.md section 7 and the read-only role ravencia_ro): without them the restore below stops at the first
# GRANT and every deploy's migration rehearsal and the monthly drill fail. restore-roles.sql creates them NOLOGIN; the drill
# itself logs in as marketplacehub.
restore_roles_sql="$(< "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)/restore-roles.sql")"
sudo docker exec "$db_container" psql -X -q -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub -c "$restore_roles_sql" >/dev/null
echo "Restore drill: isolated PostgreSQL is ready."

sudo docker run --rm \
  -v "$backup_volume:/backup:ro" \
  "$postgres_image" sh -ceu "cd '/backup/$backup_set'; sha256sum -c SHA256SUMS; test -s manifest.json; pg_restore --list database.dump >/dev/null"

sudo docker run --rm --network "$network" \
  -e PGHOST=postgres -e PGDATABASE=marketplacehub -e PGUSER=marketplacehub \
  -v "$password_file:/run/secrets/postgres_password:ro" \
  -v "$backup_volume:/backup:ro" \
  "$postgres_image" sh -ceu "export PGPASSWORD=\"\$(cat /run/secrets/postgres_password)\"; pg_restore --exit-on-error --no-owner --dbname=marketplacehub '/backup/$backup_set/database.dump'"
echo "Restore drill: database restored."

# Which login each step uses: the superuser's file everywhere, unless the live role layout is reproduced below.
migrate_connection_file="$connection_file"
app_connection_file="$connection_file"
roles_label=superuser
if [[ "$roles_mode" == true ]]; then
  # The dump was restored with --no-owner, so everything belongs to the superuser here, as it did on live before the
  # owner ran install-app-db-roles.sh. The script's isolated mode (explicit drill container and directory, it cannot reach the
  # live cluster or the live secrets) then moves ownership, grants and default privileges exactly as it did on live and
  # writes migrate_db_connection.txt and app_db_connection.app-role.txt, with fresh random passwords, into this
  # temporary directory (removed on exit).
  roles_script="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../scripts" && pwd -P)/install-app-db-roles.sh"
  [[ -f "$roles_script" ]] || { echo "prova: rol kurulumu betiği bulunamadı: $roles_script" >&2; exit 1; }
  if ! roles_output="$(sudo bash "$roles_script" --apply-isolated "$db_container" "$temporary_root" 2>&1)"; then
    echo "prova: rol kurulumu düştü: $(printf '%s\n' "$roles_output" | tail -n 5 | tr '\n' ' ' | cut -c1-400)" >&2
    exit 1
  fi
  migrate_connection_file="$temporary_root/migrate_db_connection.txt"
  app_connection_file="$temporary_root/app_db_connection.app-role.txt"
  # Written root:1654 0640; the bind-mounted copies are read by the non-root app user like the other drill files.
  sudo chmod 0444 "$migrate_connection_file" "$app_connection_file"
  roles_label=owner+app
  echo "Restore drill: database roles set up as on live (migrate as marketplacehub_owner, API and Worker as marketplacehub_app)."
fi

schema_count="$(sudo docker exec "$db_container" psql -U marketplacehub -d marketplacehub -Atc "select count(*) from information_schema.schemata where schema_name in ('iam','integration','ops');")"
migration_count="$(sudo docker exec "$db_container" psql -U marketplacehub -d marketplacehub -Atc 'select count(*) from public."__EFMigrationsHistory";')"
tenant_count="$(sudo docker exec "$db_container" psql -U marketplacehub -d marketplacehub -Atc 'select count(*) from iam.tenants;')"
[[ "$schema_count" == "3" ]] || { echo "Required iam/integration/ops schemas were not restored." >&2; exit 1; }
[[ "$migration_count" =~ ^[1-9][0-9]*$ ]] || { echo "Migration history is empty after restore." >&2; exit 1; }
[[ "$tenant_count" =~ ^[1-9][0-9]*$ ]] || { echo "Tenant data is empty after restore." >&2; exit 1; }
echo "Restore drill: schema and aggregate checks passed."

if [[ "$migration_only" == false ]]; then
  sudo docker run --rm -v "$backup_volume:/backup:ro" -v "$private_volume:/restore" "$postgres_image" sh -ceu "
    cd '/backup/$backup_set'
    tar -tzf private-volumes.tar.gz | awk 'BEGIN { ok=1 } /^\// { ok=0 } /(^|\/)\.\.($|\/)/ { ok=0 } END { exit ok ? 0 : 1 }'
    tar -xzf private-volumes.tar.gz -C /restore
    test -d /restore/files
    test -d /restore/dp-keys
  "
  echo "Restore drill: private volumes restored with safe paths."
  # The picture archive is outside the set's tar (backup.sh): its files come from the store beside the sets and are
  # checked one by one against the set's manifest. A missing or damaged picture is reported per file and never fails the
  # drill; an older set without a manifest has nothing to bring back here.
  # One pass (every file is hashed once); the summary and at most 20 per-file problems are shown, and any missing, corrupt
  # or unwritable picture becomes a MEDIA_ARCHIVE_WARNING line the monthly drill turns into an operator alert.
  media_restore_output="$(sudo docker run --rm -v "$backup_volume:/backup:ro" -v "$private_volume:/restore" \
    -v "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)/media-archive-restore.sh:/opt/marketplacehub/media-archive-restore.sh:ro" \
    "$postgres_image" sh -ceu "
      sh /opt/marketplacehub/media-archive-restore.sh '/backup/$backup_set' /backup/media-archive /restore/files
      chown -R 1654:1654 /restore/files
    ")" || media_restore_output="MEDIA_ARCHIVE_WARNING: the picture archive restore of $backup_set did not run to the end."
  printf '%s\n' "$media_restore_output" | grep -v '^MEDIA_RESTORE_' || true
  printf '%s\n' "$media_restore_output" | grep '^MEDIA_RESTORE_' | head -n 20 || true
  media_problems="$(printf '%s\n' "$media_restore_output" | grep -c '^MEDIA_RESTORE_' || true)"
  if (( media_problems > 0 )); then
    echo "MEDIA_ARCHIVE_WARNING: restore drill of $backup_set: $media_problems archived pictures missing, corrupt or not written (first lines above)."
  fi
  echo "Restore drill: media archive brought back from the store."
fi

common_args=(
  --network "$network"
  -e ASPNETCORE_ENVIRONMENT=Production
  -e MARKETPLACEHUB_ENVIRONMENT=PRODUCTION
  -e 'AllowedHosts=localhost;127.0.0.1'
  -e ConnectionStrings__AppDb_FILE=/run/secrets/app_db_connection
  -e Security__CredentialKey_FILE=/run/secrets/credential_key
  -e DataProtection__CertificatePath=/run/secrets/dp_certificate
  -e DataProtection__CertificatePassword_FILE=/run/secrets/dp_certificate_password
  -e Bootstrap__Enabled=false
  -e FeatureFlags__ExternalWrites=false
  -e Storage__Root=/var/lib/marketplacehub/files
  -e DataProtection__KeysRoot=/var/lib/marketplacehub/dp-keys
  -v "$credential_key_file:/run/secrets/credential_key:ro"
  -v "$certificate_file:/run/secrets/dp_certificate:ro"
  -v "$certificate_password_file:/run/secrets/dp_certificate_password:ro"
  -v "$private_volume:/var/lib/marketplacehub"
)

echo "Restore drill: validating migrations against restored database."
migrate_log="$temporary_root/migrate.log"
migrate_status=0
sudo docker run --name "$migrate_container" "${common_args[@]}" \
  -v "$migrate_connection_file:/run/secrets/app_db_connection:ro" \
  "$app_image" api/MarketplaceHub.Api.dll migrate 2>&1 | tee "$migrate_log" || migrate_status="${PIPESTATUS[0]}"
if (( migrate_status != 0 )); then
  sudo docker inspect --format 'migrate state: exit={{.State.ExitCode}} oom={{.State.OOMKilled}} error={{.State.Error}}' "$migrate_container" >&2 || true
  # The database's own complaint (permission denied, must be owner, ...) is the useful part: the first line that carries one,
  # else the last line the migration printed.
  migrate_error="$(grep -m 1 -iE 'permission denied|must be owner|PostgresException|ERROR:' "$migrate_log" || tail -n 1 "$migrate_log" || true)"
  migrate_error="$(printf '%s' "$migrate_error" | tr -s '[:space:]' ' ' | cut -c1-400)"
  if [[ "$roles_mode" == true ]]; then
    echo "prova: göç owner rolüyle düştü: $migrate_error" >&2
  else
    echo "prova: göç düştü: $migrate_error" >&2
  fi
  exit 1
fi
echo "Restore drill: migration validation passed."

if [[ "$migration_only" == true ]]; then
  applied_count="$(sudo docker exec "$db_container" psql -U marketplacehub -d marketplacehub -Atc 'select count(*) from public."__EFMigrationsHistory";')"
  printf 'Migration rehearsal passed: backup=%s migrationsBefore=%s migrationsAfter=%s roles=%s durationSeconds=%s\n' \
    "$backup_set" "$migration_count" "$applied_count" "$roles_label" "$(( $(date -u +%s) - started_at ))"
  exit 0
fi

if [[ "$keep_open" == true ]]; then
  kept=true
  printf 'Backup set open: %s in %s (durationSeconds=%s). Remove it when done: restore-drill.sh --discard %s\n' \
    "$backup_set" "$db_container" "$(( $(date -u +%s) - started_at ))" "$backup_set"
  exit 0
fi

# The restored copy must not emit scheduled reads or Stage writes while Worker startup is tested.
sudo docker exec "$db_container" psql -U marketplacehub -d marketplacehub -v ON_ERROR_STOP=1 -c "
  update integration.connection_sync_policies set \"Enabled\" = false where \"Enabled\";
  update integration.jobs set \"Status\" = 'CANCELLED', \"CompletedAt\" = now(), \"LeaseTokenHash\" = null, \"LeaseExpiresAt\" = null, \"HeartbeatAt\" = null
  where \"Status\" in ('PENDING', 'LEASED', 'RETRY_SCHEDULED', 'BLOCKED');
"
echo "Restore drill: restored scheduler and pending jobs isolated."
# What the set holds, for the monthly drill, which compares it with live (monthly-restore-drill.sh).
row_counts="$(sudo docker exec "$db_container" psql -X -U marketplacehub -d marketplacehub -Atc \
  "select format('orders=%s products=%s invoices=%s', (select count(*) from sales.orders), (select count(*) from catalog.products), (select count(*) from billing.invoices))")"
echo "Restore drill rows: $row_counts"

# A panel without its keys starts and answers "healthy" all the same, so the restored keys are tried on the restored data: the key ring of
# the set holds at least one key, and the API image's "secrets check" opens the encrypted values (store keys, webhook and authenticator
# secrets, invoice recipients). Before the API starts, which would put a fresh key into an empty ring. Counts only, never a value.
restored_keys="$(sudo docker run --rm -v "$private_volume:/restore:ro" "$postgres_image" \
  sh -ceu 'find /restore/dp-keys -maxdepth 1 -type f -name "key-*.xml" -size +0c | wc -l')"
[[ "$restored_keys" =~ ^[1-9][0-9]*$ ]] || { echo "Restore drill: the backup holds no Data Protection key (dp-keys is empty): no store key, authenticator or invoice recipient could be read after a loss." >&2; exit 1; }
# secrets_check [extra docker arguments]: its "Secrets check:" line; nothing when it gave none (an image from before the command).
secrets_check() {
  local output
  sudo docker rm -f "$secrets_container" >/dev/null 2>&1 || true
  output="$(sudo timeout -k 15 300 docker run --rm --name "$secrets_container" "${common_args[@]}" \
    -v "$app_connection_file:/run/secrets/app_db_connection:ro" "$@" "$app_image" api/MarketplaceHub.Api.dll secrets check 2>&1)" || true
  grep -m 1 -E '^Secrets check: readable=[0-9]+ total=[0-9]+( [A-Za-z]+=[0-9]+/[0-9]+)*$' <<<"$output" || true
}
secrets_result=unchecked
secrets_line="$(secrets_check)"
if [[ "$secrets_line" =~ readable=([0-9]+)\ total=([0-9]+) ]] && (( BASH_REMATCH[2] > 0 )); then
  secrets_readable="${BASH_REMATCH[1]}"
  secrets_total="${BASH_REMATCH[2]}"
  echo "Restore drill: $secrets_line"
  if (( secrets_readable == 0 )); then
    echo "Restore drill: none of the $secrets_total encrypted values opens with the restored key ring and the certificate in $secrets_root." >&2
    exit 1
  elif (( secrets_readable < secrets_total )); then
    # Some do not open. Values the live panel cannot open either are no fault of the backup: the same restored data is read once more with
    # the live key ring (mounted read-only). Not with the escrow's certificate, whose own age could hide behind that answer.
    live_keys_volume="${RAVENCIA_DRILL_LIVE_KEYS_VOLUME:-marketplacehub_dp_keys}"
    live_line=""
    if [[ -z "$escrow_root" ]] && sudo docker volume inspect "$live_keys_volume" >/dev/null 2>&1; then
      live_line="$(secrets_check -v "$live_keys_volume:/var/lib/marketplacehub-live-keys:ro" -e DataProtection__KeysRoot=/var/lib/marketplacehub-live-keys)"
    fi
    if [[ ! "$live_line" =~ readable=([0-9]+)\  ]]; then
      echo "Restore drill: $(( secrets_total - secrets_readable )) of $secrets_total encrypted values do not open with the restored keys, and the live keys could not be asked for comparison." >&2
      exit 1
    elif (( BASH_REMATCH[1] > secrets_readable )); then
      echo "Restore drill: the restored keys open $secrets_readable of $secrets_total encrypted values, the live ones ${BASH_REMATCH[1]}: the backup lacks a key." >&2
      exit 1
    fi
    echo "Restore drill: the live keys do not open the other $(( secrets_total - secrets_readable )) either, so the backup is not at fault."
  fi
  secrets_result="$secrets_readable/$secrets_total"
else
  echo "Restore drill: whether the encrypted values open was NOT checked (this image has no \"secrets check\", or it gave no answer)."
fi

sudo docker run -d --name "$api_container" "${common_args[@]}" \
  -v "$app_connection_file:/run/secrets/app_db_connection:ro" \
  "$app_image" api/MarketplaceHub.Api.dll >/dev/null
for _ in $(seq 1 30); do
  if sudo docker exec "$api_container" dotnet api/MarketplaceHub.Api.dll healthcheck >/dev/null 2>&1; then break; fi
  sleep 1
done
if ! sudo docker exec "$api_container" dotnet api/MarketplaceHub.Api.dll healthcheck >/dev/null 2>&1; then
  echo "prova: API sağlığı ${roles_label} girişiyle düştü." >&2
  sudo docker inspect --format 'api state: status={{.State.Status}} exit={{.State.ExitCode}} oom={{.State.OOMKilled}} error={{.State.Error}}' "$api_container" >&2
  sudo docker logs --tail 80 "$api_container" >&2
  exit 1
fi
echo "Restore drill: API health passed."

sudo docker run -d --name "$worker_container" "${common_args[@]}" \
  -v "$app_connection_file:/run/secrets/app_db_connection:ro" \
  -e Worker__HealthFile=/tmp/marketplacehub-worker-heartbeat \
  "$app_image" worker/MarketplaceHub.Worker.dll >/dev/null
for _ in $(seq 1 30); do
  if sudo docker exec "$worker_container" sh -c 'test -s /tmp/marketplacehub-worker-heartbeat' >/dev/null 2>&1; then break; fi
  sleep 1
done
if ! sudo docker exec "$worker_container" sh -c 'test -s /tmp/marketplacehub-worker-heartbeat'; then
  echo "prova: Worker sağlığı ${roles_label} girişiyle düştü." >&2
  sudo docker inspect --format 'worker state: status={{.State.Status}} exit={{.State.ExitCode}} oom={{.State.OOMKilled}} error={{.State.Error}}' "$worker_container" >&2
  sudo docker logs --tail 80 "$worker_container" >&2
  exit 1
fi
echo "Restore drill: Worker health passed."

duration_seconds="$(( $(date -u +%s) - started_at ))"
printf 'Restore drill passed: backup=%s schemas=%s migrations=%s tenants=%s api=healthy worker=healthy secrets=%s roles=%s durationSeconds=%s\n' \
  "$backup_set" "$schema_count" "$migration_count" "$tenant_count" "$secrets_result" "$roles_label" "$duration_seconds"
