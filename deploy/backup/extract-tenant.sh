#!/usr/bin/env bash
# One workspace back from a backup, while the others work (tenant plan 6.1; docs/RUNBOOK-GERI-ALMA.md section 3b). The backup set
# stands open beside production (restore-drill.sh --keep-open <set> <image>): its database is at the release's own schema.
#
#   report <set> <workspace code>                               counts only: missing, changed and newer rows, table by table
#   apply  <set> <workspace code> <table>[,<table>...] [--only-missing]   writes the named tables back, in one transaction
#   files  <set> <workspace code>                               copies the workspace's missing files back
#
# Which tables belong to a workspace, and which are never written back (jobs, events, what was sent to a marketplace), is in
# tenant-tables.txt. apply and files want the workspace closed; the installation's own workspace is refused (it is restored whole).
set -Eeuo pipefail

if (( EUID == 0 )); then
  sudo() { "$@"; }
fi
fail() { echo "extract-tenant: $*" >&2; exit 1; }
usage() { sed -n 's/^#   \(report\|apply\|files\) /extract-tenant.sh \1 /p' "${BASH_SOURCE[0]}" >&2; exit 2; }

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
tables_file="${RAVENCIA_TENANT_TABLES:-$here/tenant-tables.txt}"
[[ $# -ge 3 ]] || usage
command="$1" backup_set="$2" code="$3"
[[ "$backup_set" =~ ^[0-9]{8}T[0-9]{6}Z$ ]] || fail "the backup set must be a UTC timestamp directory name"
[[ "$code" =~ ^[a-z0-9][a-z0-9-]{0,62}$ ]] || fail "not a workspace code: $code"

side_prefix="marketplacehub_recover_${backup_set,,}"
side_db="${side_prefix}_db"
live_db="$(sudo docker ps -q --filter label=com.docker.compose.project=marketplacehub --filter label=com.docker.compose.service=postgres | sed -n 1p)"
[[ -n "$live_db" ]] || fail "the production database container is not running"
sudo docker container inspect "$side_db" >/dev/null 2>&1 || fail "the backup set is not open (restore-drill.sh --keep-open $backup_set <image>)"

db() { sudo docker exec -i "$1" psql -X -q -At -v ON_ERROR_STOP=1 -U marketplacehub -d marketplacehub "${@:2}"; }
# "docker exec -i" takes everything its caller's input still holds, the list a loop reads included: only the *_from calls get any.
side() { db "$side_db" "$@" </dev/null; }
live() { db "$live_db" "$@" </dev/null; }
side_from() { db "$side_db" "$@"; }
live_from() { db "$live_db" "$@"; }

# A row is carried by its columns' names: both databases must be at the same migration.
schema_sql='select md5(string_agg("MigrationId", chr(10) order by "MigrationId")) from public."__EFMigrationsHistory"'
[[ "$(side -c "$schema_sql")" == "$(live -c "$schema_sql")" ]] || fail "the opened backup and production are at different migrations: open it with the running release's image"

tenant="$(live -c "select \"Id\" from iam.tenants where \"Code\" = '$code'")"
[[ "$tenant" =~ ^[0-9a-f-]{36}$ ]] || fail "production has no workspace '$code'"
[[ "$(side -c "select count(*) from iam.tenants where \"Id\" = '$tenant'")" == 1 ]] || fail "the backup set is older than the workspace '$code'"
[[ "$(live -c "select count(*) from iam.bootstrap_state where \"Key\" = 'initial-owner' and \"TenantId\" = '$tenant'")" == 0 ]] ||
  fail "'$code' is the installation's own workspace: restore the database whole (docs/RUNBOOK-GERI-ALMA.md section 3)"
# The people of the workspace as the backup knew them: their accounts carry no workspace of their own.
people="$(side -c "select coalesce(string_agg(quote_literal(\"UserId\"), ',' order by \"UserId\"), 'null') from iam.tenant_memberships where \"TenantId\" = '$tenant'")"

require_closed() {
  [[ "$(live -c "select \"Status\" from iam.tenants where \"Id\" = '$tenant'")" == DISABLED ]] || fail "'$code' is open: close it first in Admin Paneli"
  # Rows written back while its permanent deletion waits or runs would go again with the worker's next pass.
  [[ "$(live -c "select count(*) from iam.tenants where \"Id\" = '$tenant' and \"DeletionRequestedAt\" is not null and \"DeletedAt\" is null")" == 0 ]] ||
    fail "'$code' is about to be deleted for good: take the request back in Admin Paneli first (one that has begun ends within minutes)"
}

rows_of() { # <table> <key>: which rows of the table are the workspace's
  case "$2" in
    tenant) printf '"TenantId" = '"'%s'" "$tenant" ;;
    user) if [[ "$1" == iam.users ]]; then printf '"Id"::text in (%s)' "$people"; else printf '"UserId"::text in (%s)' "$people"; fi ;;
    *) fail "$1 is not written back" ;;
  esac
}
columns_of() { side -c "select string_agg(quote_ident(attname), ',' order by attnum) from pg_attribute where attrelid = '$1'::regclass and attnum > 0 and not attisdropped and attgenerated = ''"; }
same_key() { # <table>: the primary key's columns of a and b are the same
  side -c "select string_agg(format('a.%1\$I = b.%1\$I', attname), ' and ') from pg_index join pg_attribute on attrelid = indrelid and attnum = any(indkey) where indrelid = '$1'::regclass and indisprimary"
}
exists() { [[ "$(side -c "select to_regclass('$1') is not null")" == t ]]; }

report() {
  local table key restore note columns where total=0
  side -c 'set client_min_messages = warning; drop schema if exists recover_live cascade; create schema recover_live;'
  printf '%-52s %9s %9s %9s  %s\n' table missing changed newer 'written back'
  while IFS='|' read -r table key restore note; do
    [[ "$table" != \#* && -n "$table" && "$restore" != never ]] || continue
    exists "$table" || continue
    where="$(rows_of "$table" "$key")" columns="$(columns_of "$table")"
    side -c "create table recover_live.\"$table\" (like $table)"
    live -c "copy (select $columns from $table where $where) to stdout" | side_from -c "copy recover_live.\"$table\" ($columns) from stdin"
    local counts
    # "not (a is null)": on a whole row "a is not null" is false as soon as one column is empty.
    counts="$(side -F ' ' -c "select count(*) filter (where b is null), count(*) filter (where not (a is null) and not (b is null) and a::text is distinct from b::text), count(*) filter (where a is null)
      from (select $columns from $table where $where) a full join (select $columns from recover_live.\"$table\") b on $(same_key "$table")")"
    side -c "drop table recover_live.\"$table\""
    total=$((total + 1))
    # shellcheck disable=SC2086
    [[ "$counts" == "0 0 0" ]] || printf '%-52s %9s %9s %9s  %s\n' "$table" $counts "$restore"
  done < "$tables_file"
  side -c 'set client_min_messages = warning; drop schema recover_live cascade'
  echo "Compared $total tables of '$code' with $backup_set; a table that is not listed is the same. Nothing was written."
}

apply() {
  local wanted="$1" only_missing="$2" table key restore note columns where match list=() index=0 hold=false
  require_closed
  [[ "$wanted" =~ ^[a-z_.,]+$ ]] || fail "tables: schema.table[,schema.table...]"
  while IFS='|' read -r table key restore note; do
    [[ ",$wanted," == *",$table,"* ]] || continue
    [[ "$restore" != never ]] || fail "$table is never written back: $note"
    exists "$table" || fail "there is no table $table"
    [[ "$only_missing" == false ]] || restore=missing
    list+=("$table|$key|$restore")
  done < "$tables_file"
  (( ${#list[@]} == $(tr ',' '\n' <<<"$wanted" | sort -u | grep -c .) )) || fail "a named table is not in tenant-tables.txt"

  # An old amount or price, or a switch that was open then, would go to the marketplaces with the stock check the reopening ends with.
  [[ ! ",$wanted" =~ ,(catalog|inventory|integration)\. ]] || hold=true

  # One transaction, written by the database's superuser with triggers and foreign keys off (nothing is announced, the order of the
  # tables does not matter); every foreign key of a written table is checked before the commit. A read that breaks off ends the stream
  # before "commit", so nothing stays.
  {
    echo "begin; set local lock_timeout = '10s'; set local session_replication_role = replica;"
    echo "do \$\$ begin if not exists (select 1 from iam.tenants where \"Id\" = '$tenant' and \"Status\" = 'DISABLED' and (\"DeletionRequestedAt\" is null or \"DeletedAt\" is not null) for update) then raise exception 'the workspace is open or about to be deleted'; end if; end \$\$;"
    for entry in "${list[@]}"; do
      IFS='|' read -r table key restore <<<"$entry"
      where="$(rows_of "$table" "$key")" columns="$(columns_of "$table")" match="$(same_key "$table")" index=$((index + 1))
      echo "create temp table back_$index (like $table including generated) on commit drop;"
      echo "copy back_$index ($columns) from stdin;"
      side -c "copy (select $columns from $table where $where) to stdout"
      echo '\.'
      if [[ "$restore" == all ]]; then
        echo "with done as (update $table a set ($columns) = (select $columns from back_$index b where $match) where $where and exists (select 1 from back_$index b where $match and a::text is distinct from b::text) returning 1) select '$table: ' || count(*) || ' changed rows written back' from done;"
      fi
      echo "with done as (insert into $table ($columns) overriding system value select $columns from back_$index b where not exists (select 1 from $table a where $match) returning 1) select '$table: ' || count(*) || ' missing rows added' from done;"
    done
    cat <<SQL
do \$\$
declare key record; lost bigint;
begin
  for key in
    select conrelid::regclass::text as child, confrelid::regclass::text as parent,
      (select string_agg(format('c.%I = p.%I', c.attname, p.attname), ' and ') from unnest(conkey, confkey) as pair(child, parent)
        join pg_attribute c on c.attrelid = conrelid and c.attnum = pair.child join pg_attribute p on p.attrelid = confrelid and p.attnum = pair.parent) as same,
      (select string_agg(format('c.%I is not null', attname), ' and ') from pg_attribute where attrelid = conrelid and attnum = any(conkey)) as filled
    from pg_constraint where contype = 'f' and conrelid::regclass::text = any(string_to_array('$wanted', ','))
  loop
    execute format('select count(*) from %s c where %s and not exists (select 1 from %s p where %s)', key.child, key.filled, key.parent, key.same) into lost;
    if lost > 0 then raise exception '% rows of % have no row in %: name that table too', lost, key.child, key.parent; end if;
  end loop;
end \$\$;
-- A store that comes back stays passive: only the reopening tests it and makes it active (as TenantLifecycleService.CloseAsync leaves it).
update integration.platform_connections set "StatusBeforeTenantClose" = "Status", "Status" = 'DISABLED', "DisabledAt" = now(), "ReopenState" = null, "Version" = "Version" + 1
  where "TenantId" = '$tenant' and "Status" in ('ACTIVE', 'VERIFIED');
with closed as (update integration.connection_sync_policies set "Enabled" = false, "Version" = "Version" + 1
  where $hold and "TenantId" = '$tenant' and "ResourceType" in ('PRICE_WRITE', 'STOCK_WRITE') and "Enabled" returning "ConnectionId")
  select 'Automatic price and stock sending closed for ' || count(distinct "ConnectionId") || ' stores: open it once their stock and prices are checked.' from closed where $hold having count(*) > 0;
-- A new store's first send that the backup still had to come waits for that hand too: its time has passed since.
with waiting as (update integration.platform_connections set "FirstSendState" = 'OFF', "FirstSendAt" = null
  where $hold and "TenantId" = '$tenant' and "FirstSendState" <> 'OFF' returning 1)
  select 'First price and stock sending of ' || count(*) || ' new stores taken back: open it once their stock and prices are checked.' from waiting where $hold having count(*) > 0;
-- One that was deleted for good is a closed workspace again: it can be reopened. Closed as of now: a backup from before this holds nothing of it.
update iam.tenants set "DeletionRequestedAt" = null, "DeletionStartedAt" = null, "DeletedAt" = null, "ClosedAt" = now(), "Version" = "Version" + 1 where "Id" = '$tenant' and "DeletedAt" is not null;
insert into ops.audit_logs ("TenantId", "Action", "TargetType", "TargetId", "Reason", "CorrelationId", "CreatedAt")
  values ('$tenant', 'TENANT_ROWS_RESTORED', 'Tenant', '$tenant', left('$backup_set: $wanted', 512), 'extract-tenant', now());
commit;
select 'Written back.';
SQL
  } | live_from -f -
}

files() {
  require_closed
  local volume image folder="${tenant//-/}"
  volume="$(sudo docker volume ls -q --filter label=com.docker.compose.project=marketplacehub --filter label=com.docker.compose.volume=app_files | sed -n 1p)"
  [[ -n "$volume" ]] || fail "production's file volume was not found"
  image="$(sudo docker container inspect --format '{{.Config.Image}}' "$side_db")"
  # A file has its final name once it is whole and never changes: only what is not there is copied.
  sudo docker run --rm --network none -v "${side_prefix}_private:/from:ro" -v "$volume:/to" "$image" sh -ceu "
    test -d /from/files/$folder || { echo 'The backup holds no file of the workspace.'; exit 0; }
    before=\$(find /to/$folder -type f 2>/dev/null | wc -l)
    tar -C /from/files -cf - $folder | tar -C /to --skip-old-files -xf -
    echo \"Files: \$(( \$(find /to/$folder -type f | wc -l) - before )) brought back, \$before were there.\""
}

case "$command" in
  report) [[ $# -eq 3 ]] || usage; report ;;
  apply)
    [[ $# -eq 4 || ( $# -eq 5 && "$5" == --only-missing ) ]] || usage
    apply "$4" "$([[ $# -eq 5 ]] && echo true || echo false)" ;;
  files) [[ $# -eq 3 ]] || usage; files ;;
  *) usage ;;
esac
