#!/usr/bin/env bash
# Audit OPS-005: docs/RUNBOOK-FELAKET.md names real scripts, flags, secret files, volumes and units. A runbook nobody can
# run end to end rots quietly, so what it cites is compared with the repository on every Validate: each deploy/ path
# exists, the flags and variables it tells the operator to use are read by the scripts, the escrow's file list and the
# quarantine SQL are the ones the code and the other runbook hold. (It cannot prove the steps work together; the
# drill in its last section does that.)
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "disaster runbook"

runbook_file="$repository_root/docs/RUNBOOK-FELAKET.md"
if [[ ! -f "$runbook_file" ]]; then fail "docs/RUNBOOK-FELAKET.md exists"; finish "disaster runbook"; exit 1; fi
pass "docs/RUNBOOK-FELAKET.md exists"
runbook="$(cat "$runbook_file")"
file_text() { cat "$repository_root/$1"; }

# Every deploy/ path the runbook cites exists (deploy/secrets holds files that are never in git).
missing=""
while IFS= read -r cited; do
  cited="${cited%%[.,;:)\`]}"
  case "$cited" in deploy/secrets|deploy/secrets/*) continue ;; esac
  [[ -e "$repository_root/$cited" ]] || missing+="$cited "
done < <(printf '%s\n' "$runbook" | grep -oE 'deploy/[A-Za-z0-9_./@-]+' | sort -u)
assert_eq "" "$missing" "every deploy/ path the runbook cites exists"

# The scripts it tells the operator to run, by name.
for script in deploy/scripts/fast-deploy.sh deploy/scripts/install-ci-deploy.sh deploy/scripts/install-readonly-access.sh \
  deploy/scripts/install-crowdsec.sh deploy/scripts/install-backup-timer.sh deploy/backup/restore-drill.sh \
  deploy/backup/secrets-escrow.sh deploy/docker/daemon.json; do
  assert_contains "$runbook" "$script" "the runbook names $script"
done

# The quarantine flag and the deploy variables are real and read by fast-deploy.sh.
fast_deploy="$(file_text deploy/scripts/fast-deploy.sh)"
assert_contains "$runbook" "--disable-external-writes" "the runbook makes --disable-external-writes part of the first deploy"
assert_contains "$fast_deploy" "--disable-external-writes) disable_external_writes=true" "fast-deploy.sh knows --disable-external-writes"
assert_contains "$runbook" "RAVENCIA_MIGRATION_REHEARSAL=never" "the runbook skips the migration rehearsal on the restored copy"
assert_contains "$fast_deploy" 'RAVENCIA_MIGRATION_REHEARSAL:-' "fast-deploy.sh reads RAVENCIA_MIGRATION_REHEARSAL"
# shellcheck disable=SC2016 # literal text of the runbook
assert_contains "$runbook" 'DEPLOY_REVISION="$(git rev-parse HEAD)"' "the runbook passes DEPLOY_REVISION"
assert_contains "$fast_deploy" 'DEPLOY_REVISION:-' "fast-deploy.sh reads DEPLOY_REVISION"
production="$(file_text deploy/compose/compose.production.yaml)"
for key in MARKETPLACEHUB_EXTERNAL_WRITES_ENABLED MARKETPLACEHUB_INVOICE_MARKETPLACE_DELIVERY_WRITES_ENABLED; do
  assert_contains "$runbook" "$key=false" "the runbook writes $key=false into production.env"
  assert_contains "$production" "\${$key:-false}" "compose.production.yaml defaults $key to false"
done

# The escrow's file list is the code's.
escrow_line="$(grep -E '^escrow_files=' "$repository_root/deploy/backup/secrets-escrow.sh")"
for name in credential_key.txt dp_certificate.pfx dp_certificate_password.txt production.env; do
  assert_contains "$escrow_line" "$name" "secrets-escrow.sh escrows $name"
  assert_contains "$runbook" "$name" "the runbook restores $name"
done
for name in postgres_password.txt app_db_connection.txt alert_sync_token.txt; do
  assert_not_contains "$escrow_line" "$name" "$name is not escrowed (the runbook creates it)"
  assert_contains "$runbook" "$name" "the runbook creates $name"
done

# The optional APNs key: the runbook's own lines put it back when the escrow holds it, and otherwise say so and clear its ids.
assert_contains "$(file_text deploy/backup/secrets-escrow.sh)" "escrow_files+=(apns_key.txt)" "secrets-escrow.sh escrows an installed APNs key"
apns_step="$(sed -n '/^if \[ -s ~\/escrow-secrets\/apns_key.txt \]/,/^fi$/p' "$repository_root/docs/RUNBOOK-FELAKET.md")"
assert_contains "$apns_step" "else" "the runbook has the APNs key step"
restore_home="$(mktemp -d)"
mkdir -p "$restore_home/escrow-secrets"
run_apns_step() {
  # The two commands are only named: test-install-apns-key.sh runs the script itself.
  # shellcheck disable=SC2016
  HOME="$restore_home" bash -c 'sudo() { echo "sudo $*"; }; bash() { echo "bash $*"; }; eval "$1"' _ "$apns_step"
}
output="$(run_apns_step)"
assert_contains "$output" "Emanette APNs anahtarı yok" "an escrow without the key: the step says so"
assert_contains "$output" "bash deploy/scripts/install-apns-key.sh --remove" "and clears the ids that came with production.env"
echo key > "$restore_home/escrow-secrets/apns_key.txt"
output="$(run_apns_step)"
assert_contains "$output" "sudo install -o root -g 1654 -m 0640 $restore_home/escrow-secrets/apns_key.txt deploy/secrets/" "an escrow with the key: the step puts it back"
assert_not_contains "$output" "--remove" "and keeps its ids"
rm -rf -- "${restore_home:?}"

# Volumes, project name and the private-volumes layout.
compose="$(file_text deploy/compose/compose.yaml)"
assert_contains "$compose" "name: marketplacehub" "the Compose project is marketplacehub (volume and network names)"
for volume in app_files dp_keys; do
  assert_contains "$compose" "  $volume: {}" "compose.yaml has the $volume volume"
  assert_contains "$runbook" "marketplacehub_$volume" "the runbook restores marketplacehub_$volume"
done
assert_contains "$(file_text deploy/backup/backup.sh)" "files dp-keys" "backup.sh packs files and dp-keys into private-volumes.tar.gz"
# shellcheck disable=SC2016 # literal text of the runbook
assert_contains "$runbook" 'test -d "$t/files" && test -d "$t/dp-keys"' "the runbook expects files and dp-keys in the tar"

# The pinned PostgreSQL image is read from compose.yaml the way monthly-restore-drill.sh reads it.
image="$(sed -nE 's/^[[:space:]]*image: (postgres:[^[:space:]]+@sha256:[0-9a-f]{64})[[:space:]]*$/\1/p' "$repository_root/deploy/compose/compose.yaml" | head -n 1)"
assert_contains "$image" "postgres:" "the runbook's sed finds the pinned PostgreSQL image in compose.yaml"
assert_contains "$runbook" "sed -nE 's/^[[:space:]]*image: (postgres:[^[:space:]]+@sha256:[0-9a-f]{64})[[:space:]]*\$/\\1/p' deploy/compose/compose.yaml" "the runbook uses the same sed as monthly-restore-drill.sh"

# The quarantine SQL and the role creation are the geri-alma runbook's and restore-drill.sh's.
rollback_runbook="$(file_text docs/RUNBOOK-GERI-ALMA.md)"
quarantine="where \\\"Status\\\" in ('PENDING', 'LEASED', 'RETRY_SCHEDULED', 'BLOCKED');"
assert_contains "$runbook" "$quarantine" "the quarantine SQL selects the same job states"
assert_contains "$rollback_runbook" "$quarantine" "RUNBOOK-GERI-ALMA.md holds the same quarantine SQL"
assert_contains "$runbook" "'RESTORE_QUARANTINE'" "the quarantine marks jobs RESTORE_QUARANTINE"
assert_contains "$runbook" "deploy/backup/restore-roles.sql" "the runbook creates the dump's roles with restore-roles.sql before pg_restore"
assert_contains "$(file_text deploy/backup/restore-drill.sh)" "restore-roles.sql" "restore-drill.sh creates the dump's roles with the same file"
for role in marketplacehub_owner marketplacehub_app ravencia_ro; do
  assert_contains "$(file_text deploy/backup/restore-roles.sql)" "'$role'" "restore-roles.sql creates $role"
done
assert_contains "$runbook" "install-readonly-db-role.sh" "the runbook has the read-only role refreshed after a real restore"

# The units the runbook starts exist.
for unit in ravencia-secrets-escrow.service ravencia-alert@.service ravencia-backup.service; do
  if [[ -f "$repository_root/deploy/systemd/$unit" ]]; then pass "deploy/systemd/$unit exists"; else fail "deploy/systemd/$unit exists"; fi
done

# The new server's address never goes into this public repository: the runbook names the places the checks read it from instead.
assert_not_contains "$runbook" "sunucu IP'sini güncelleyin" "the runbook does not ask for the address in CLAUDE.md"
assert_contains "$runbook" "gh secret set RAVENCIA_RO_KNOWN_HOSTS --env ship" "the runbook renews the live check's address (ship environment)"
assert_contains "$runbook" "gh secret set RAVENCIA_RO_KNOWN_HOSTS -R emrekks/ravencia-ozel" "the runbook renews the private repository's address"
# shellcheck disable=SC2016 # literal text of the runbook
assert_contains "$runbook" '`ssh-host`' "the runbook renews the private repository's ssh-host file"
# The panel starts "healthy" without its keys: the runbook asks the API image itself, with a command it knows.
assert_contains "$runbook" "MarketplaceHub.Api.dll secrets check" "the runbook checks that the encrypted values open"
assert_contains "$(file_text src/MarketplaceHub.Api/Common/CommandLine.cs)" '"secrets"' "the API knows the secrets command"

# The set is copied into a directory that exists, and the TTL command shows a TTL.
assert_contains "$runbook" "mkdir -p ~/ravencia-restore" "the runbook creates ~/ravencia-restore before the scp"
assert_contains "$runbook" "dig +noall +answer panel.ravencia.com A" "the runbook reads the TTL with dig"

# Linked from where the operator starts.
assert_contains "$rollback_runbook" "RUNBOOK-FELAKET.md" "RUNBOOK-GERI-ALMA.md points to the disaster runbook"
assert_contains "$(file_text docs/CI-CD-DEPLOY.md)" "RUNBOOK-FELAKET.md" "CI-CD-DEPLOY.md points to the disaster runbook"

finish "disaster runbook"
