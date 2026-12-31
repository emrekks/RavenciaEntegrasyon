#!/usr/bin/env bash
# One workspace back from an opened backup (deploy/backup/extract-tenant.sh): the counts, what is written and what never is, and
# the refusals. Real PostgreSQL, no Docker: one throwaway cluster on 127.0.0.1 holds "production" and "the backup" as two
# databases, and a stand-in for docker sends each container's psql to its database.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "one workspace back from a backup"

bin="${PG_BIN:-}"
if [[ -z "$bin" ]] && command -v initdb >/dev/null 2>&1; then bin="$(dirname -- "$(command -v initdb)")"; fi
if [[ -z "$bin" ]]; then
  for candidate in /usr/lib/postgresql/*/bin /c/Program\ Files/PostgreSQL/*/bin; do
    if [[ -x "$candidate/initdb" || -x "$candidate/initdb.exe" ]]; then bin="$candidate"; fi
  done
fi
if [[ -z "$bin" ]]; then
  [[ -z "${GITHUB_ACTIONS:-}" ]] || { fail "PostgreSQL binaries are missing on this runner"; finish "one workspace back from a backup"; }
  echo "  skip no PostgreSQL binaries found (set PG_BIN); runs in CI"
  exit 0
fi
native() { if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi; }
work="$(mktemp -d)"
# initdb refuses root: a root shell (a cloud machine) runs the cluster as another user.
as=()
if [[ "$OSTYPE" == linux* ]] && (( EUID == 0 )); then as=(setpriv --reuid=65534 --regid=65534 --clear-groups); chmod 0777 "$work"; fi
trap '"${as[@]}" "$bin/pg_ctl" -D "$(native "$work/cluster")" -m immediate -w stop >/dev/null 2>&1 || true; rm -rf -- "$work"' EXIT
export PGPASSWORD="extract$RANDOM$RANDOM"
printf '%s' "$PGPASSWORD" > "$work/pg-password"; chmod 0644 "$work/pg-password"
"${as[@]}" "$bin/initdb" -D "$(native "$work/cluster")" -U marketplacehub --auth=scram-sha-256 --pwfile="$(native "$work/pg-password")" --encoding=UTF8 --locale=C --no-sync >/dev/null
socket_option=()
[[ "$OSTYPE" != linux* ]] || socket_option=(-c "unix_socket_directories=$work")
started=false
for _ in 1 2 3 4 5; do
  port=$((20000 + (RANDOM % 20000)))
  if "${as[@]}" "$bin/pg_ctl" -D "$(native "$work/cluster")" -l "$(native "$work/server.log")" -w -t 60 -o "-p $port -c listen_addresses=127.0.0.1 -c fsync=off ${socket_option[*]}" start >/dev/null 2>&1; then started=true; break; fi
done
[[ "$started" == true ]] || { fail "a PostgreSQL cluster could not be started"; finish "one workspace back from a backup"; }
sql() { "$bin/psql" -X -q -At -h 127.0.0.1 -p "$port" -U marketplacehub -d "$1" -v ON_ERROR_STOP=1 "${@:2}"; }

mkdir -p "$work/bin" "$work/side-files/files" "$work/live-files"
cat > "$work/bin/sudo" <<'EOS'
#!/usr/bin/env bash
exec "$@"
EOS
cat > "$work/bin/docker" <<'EOS'
#!/usr/bin/env bash
set -eu
case "$1 $2" in
  "ps -q") echo live ;;
  "volume ls") echo live_files ;;
  "container inspect") [[ "$*" == *marketplacehub_recover_20261228t203000z_db* ]] || exit 1; [[ "$3" != --format ]] || echo image ;;
  "exec -i")
    [[ "$3" == live ]] && database=live || database=side
    shift 4; args=()
    while (($#)); do if [[ "$1" == -d ]]; then args+=(-d "$database"); shift 2; else args+=("$1"); shift; fi; done
    # As the real one: all of the caller's input goes to the container, whether its program reads it or not.
    cat > "$EXTRACT_WORK/stdin.$$"
    "$EXTRACT_PG_BIN/psql" -h 127.0.0.1 -p "$EXTRACT_PG_PORT" "${args[@]}" < "$EXTRACT_WORK/stdin.$$" || { code=$?; rm -f "$EXTRACT_WORK/stdin.$$"; exit "$code"; }
    rm -f "$EXTRACT_WORK/stdin.$$" ;;
  "run --rm") script="${*: -1}"; script="${script//\/from/$EXTRACT_WORK/side-files}"; exec sh -ceu "${script//\/to/$EXTRACT_WORK/live-files}" ;;
  *) echo "docker stand-in: unexpected $*" >&2; exit 2 ;;
esac
EOS
chmod +x "$work/bin/sudo" "$work/bin/docker"

ada=11111111-1111-1111-1111-111111111111 own=22222222-2222-2222-2222-222222222222 bora=33333333-3333-3333-3333-333333333333
cat > "$work/schema.sql" <<SQL
create schema iam; create schema integration; create schema sales; create schema billing; create schema ops;
create table public."__EFMigrationsHistory" ("MigrationId" text primary key);
insert into public."__EFMigrationsHistory" values ('20261228_One');
create table iam.tenants ("Id" uuid primary key, "Code" text, "Status" text, "Version" bigint default 1, "ClosedAt" timestamptz default '2026-01-01', "DeletionRequestedAt" timestamptz, "DeletionStartedAt" timestamptz, "DeletedAt" timestamptz);
create table iam.bootstrap_state ("Key" text primary key, "TenantId" uuid);
create table iam.users ("Id" uuid primary key, "Email" text);
create table iam.tenant_memberships ("TenantId" uuid, "UserId" uuid references iam.users, primary key ("TenantId", "UserId"));
create table integration.platform_connections ("Id" uuid primary key, "TenantId" uuid, "Status" text, "StatusBeforeTenantClose" text, "DisabledAt" timestamptz, "ReopenState" text, "Version" bigint, "FirstSendState" text, "FirstSendAt" timestamptz);
create table integration.connection_sync_policies ("Id" uuid primary key, "TenantId" uuid, "ConnectionId" uuid, "ResourceType" text, "Enabled" boolean, "Version" bigint);
create table integration.jobs ("Id" uuid primary key, "TenantId" uuid);
create table sales.orders ("Id" uuid primary key, "TenantId" uuid, "Name" text, "Data" jsonb, "Upper" text generated always as (upper("Name")) stored);
create table sales.order_lines ("Id" uuid primary key, "TenantId" uuid, "OrderId" uuid references sales.orders, "Price" numeric default 10, "Note" text);
create table billing.invoices ("Id" uuid primary key, "TenantId" uuid, "Status" text);
create table ops.audit_logs ("Id" bigint generated always as identity primary key, "TenantId" uuid, "Action" text not null, "TargetType" text not null, "TargetId" text, "Reason" text not null, "CorrelationId" text not null, "CreatedAt" timestamptz not null);
insert into iam.tenants values ('$ada', 'ada-moda', 'DISABLED'), ('$own', 'ravencia', 'ACTIVE'), ('$bora', 'bora', 'ACTIVE');
insert into iam.bootstrap_state values ('initial-owner', '$own');
insert into iam.users values ('$ada', 'ece@example.invalid'), ('$bora', 'can@example.invalid');
insert into iam.tenant_memberships values ('$ada', '$ada'), ('$bora', '$bora');
insert into integration.platform_connections values (gen_random_uuid(), '$ada', 'ACTIVE', null, null, null, 1, 'SCHEDULED', now() - interval '1 day');
insert into integration.connection_sync_policies select gen_random_uuid(), owner::uuid, owner::uuid, resource, true, 1 from unnest(array['$ada', '$bora']) owner, unnest(array['PRICE_WRITE', 'STOCK_WRITE', 'ORDERS']) resource;
insert into integration.jobs values (gen_random_uuid(), '$ada');
insert into sales.orders select md5(n::text)::uuid, case when n <= 5 then '$ada'::uuid else '$bora'::uuid end, E'sipariş\t' || n || E'\\\\ \n', '{"a": 1}' from generate_series(1, 8) n;
insert into sales.order_lines select md5('l' || n)::uuid, case when n <= 5 then '$ada'::uuid else '$bora'::uuid end, md5(n::text)::uuid from generate_series(1, 8) n;
insert into billing.invoices values ('$ada', '$ada', 'DRAFT'), ('$own', '$ada', 'ISSUED');
insert into ops.audit_logs ("TenantId", "Action", "TargetType", "Reason", "CorrelationId", "CreatedAt") values ('$ada', 'OLD', 'x', 'x', 'x', now());
SQL
"$bin/createdb" -h 127.0.0.1 -p "$port" -U marketplacehub side
sql side -f "$(native "$work/schema.sql")"
"$bin/createdb" -h 127.0.0.1 -p "$port" -U marketplacehub -T side live
# The damage: two orders and their lines gone, one order overwritten, an invoice that went out since, one lost, the store and a person gone; an order that came after the backup.
sql live -c "
  delete from sales.order_lines where \"OrderId\" in (md5('1')::uuid, md5('2')::uuid); delete from sales.orders where \"Id\" in (md5('1')::uuid, md5('2')::uuid);
  update sales.orders set \"Name\" = 'bozuk' where \"Id\" in (md5('3')::uuid, md5('7')::uuid);
  update sales.order_lines set \"Price\" = 99 where \"Id\" in (md5('l4')::uuid, md5('l7')::uuid);
  insert into sales.orders values (gen_random_uuid(), '$ada', 'yeni', '{}');
  update billing.invoices set \"Status\" = 'ISSUED' where \"Id\" = '$ada'; delete from billing.invoices where \"Id\" = '$own';
  delete from integration.platform_connections; delete from integration.jobs; delete from ops.audit_logs;
  delete from iam.tenant_memberships where \"TenantId\" = '$ada'; delete from iam.users where \"Id\" = '$ada';"

set_name=20261228T203000Z
run() { # sets status and output
  status=0
  output="$(PATH="$work/bin:$PATH" EXTRACT_PG_BIN="$bin" EXTRACT_PG_PORT="$port" EXTRACT_WORK="$work" bash "$repository_root/deploy/backup/extract-tenant.sh" "$@" 2>&1 </dev/null)" || status=$?
}
state() { sql live -c "select string_agg(md5(t::text), ',' order by t::text) from (select * from sales.orders) t; select count(*) from sales.order_lines; select count(*) from ops.audit_logs"; }

before="$(state)"
run report "$set_name" ada-moda
assert_eq 0 "$status" "the report runs"
squeezed="$(tr -s ' ' <<<"$output")"
assert_contains "$squeezed" "sales.orders 2 1 1 all" "an order table with two rows missing, one changed and one newer"
assert_contains "$squeezed" "sales.order_lines 2 1 0 all" "the lines of the missing orders, and a changed line that has an empty column"
assert_contains "$squeezed" "billing.invoices 1 1 0 missing" "a missing invoice and one that went on"
assert_contains "$squeezed" "iam.users 1 0 0 missing" "the person whose membership is gone too"
assert_not_contains "$output" "integration.jobs" "jobs are not offered"
assert_eq "$before" "$(state)" "the report writes nothing to production"
assert_eq 0 "$(sql side -c "select count(*) from pg_namespace where nspname = 'recover_live'")" "the copy it compared with is gone"

run apply "$set_name" ada-moda sales.order_lines
assert_eq 1 "$((status != 0))" "lines without their orders are refused"
assert_contains "$output" "name that table too" "and the reason names the parent"
assert_eq "$before" "$(state)" "a refused write leaves nothing"
run apply "$set_name" ada-moda integration.jobs
assert_contains "$output" "never written back" "a job is refused"
run apply "$set_name" ada-moda sales.orders,sales.nothing
assert_contains "$output" "not in tenant-tables.txt" "an unknown table is refused"
run apply "$set_name" bora sales.orders
assert_contains "$output" "is open" "an open workspace is refused"
run apply "$set_name" ravencia sales.orders
assert_contains "$output" "own workspace" "the installation's own workspace is refused"
sql live -c "update iam.tenants set \"DeletionRequestedAt\" = now() where \"Id\" = '$ada'"
run apply "$set_name" ada-moda sales.orders,sales.order_lines
assert_contains "$output" "about to be deleted for good" "a workspace whose deletion waits is refused"
assert_eq "$before" "$(state)" "no refusal wrote anything"

# Deleted for good by now: what comes back makes it a closed workspace that can be reopened.
sql live -c "update iam.tenants set \"DeletionStartedAt\" = now(), \"DeletedAt\" = now() where \"Id\" = '$ada'"

run apply "$set_name" ada-moda sales.orders,sales.order_lines,billing.invoices,iam.users,iam.tenant_memberships,integration.platform_connections
assert_eq 0 "$status" "the named tables are written back"
[[ "$status" == 0 ]] || printf '%s\n' "$output"
assert_contains "$output" "sales.orders: 1 changed rows written back" "the overwritten order is told"
assert_eq "t" "$(sql live -c "select (select string_agg(t::text, ',' order by t::text) from sales.orders t where \"TenantId\" = '$ada' and \"Name\" <> 'yeni') = '$(sql side -c "select replace(string_agg(t::text, ',' order by t::text), '''', '''''') from sales.orders t where \"TenantId\" = '$ada'")'")" "its orders are the backup's, tabs, backslashes and line ends included"
assert_eq "1|bozuk" "$(sql live -c "select (select count(*) from sales.orders where \"Name\" = 'yeni'), (select \"Name\" from sales.orders where \"Id\" = md5('7')::uuid)")" "a newer order stays, another workspace's is not touched"
assert_eq "10|99" "$(sql live -c "select (select \"Price\" from sales.order_lines where \"Id\" = md5('l4')::uuid), (select \"Price\" from sales.order_lines where \"Id\" = md5('l7')::uuid)")" "the changed line has the backup's price again, another workspace's is not touched"
assert_eq "ISSUED,ISSUED" "$(sql live -c "select string_agg(\"Status\", ',') from billing.invoices")" "an invoice that went out is not taken back"
assert_eq "DISABLED|ACTIVE" "$(sql live -c "select \"Status\", \"StatusBeforeTenantClose\" from integration.platform_connections")" "the store comes back passive, for the reopening to test"
assert_eq "OFF|" "$(sql live -c "select \"FirstSendState\", \"FirstSendAt\" from integration.platform_connections")" "a first send whose time passed in the backup does not start by itself"
assert_eq "0" "$(sql live -c "select count(*) from integration.jobs")" "no job came back"
assert_contains "$output" "sending closed for 1 stores" "the automatic price and stock sending is closed, and told"
assert_eq "$ada ORDERS,$bora ORDERS,$bora PRICE_WRITE,$bora STOCK_WRITE" "$(sql live -c "select string_agg(\"TenantId\" || ' ' || \"ResourceType\", ',' order by \"TenantId\", \"ResourceType\") from integration.connection_sync_policies where \"Enabled\"")" "only those two switches of that workspace"
assert_eq "0" "$(sql live -c "select count(*) from iam.tenants where \"DeletionRequestedAt\" is not null or \"DeletionStartedAt\" is not null or \"DeletedAt\" is not null")" "its deletion is taken back"
assert_eq "t" "$(sql live -c "select \"ClosedAt\" > now() - interval '1 hour' from iam.tenants where \"Id\" = '$ada'")" "it counts as closed now, so an earlier backup is not good enough to delete it again"
assert_eq "TENANT_ROWS_RESTORED" "$(sql live -c "select \"Action\" from ops.audit_logs")" "the trail tells it"
run report "$set_name" ada-moda
squeezed="$(tr -s ' ' <<<"$output")"
assert_contains "$squeezed" "sales.orders 0 0 1 all" "a second report finds only the newer order"

folder="${ada//-/}"
mkdir -p "$work/side-files/files/$folder" "$work/live-files/$folder"
echo old > "$work/side-files/files/$folder/a.pdf"; echo old > "$work/side-files/files/$folder/b.pdf"; echo now > "$work/live-files/$folder/b.pdf"
run files "$set_name" ada-moda
assert_contains "$output" "Files: 1 brought back, 1 were there." "the missing file comes back"
assert_eq "old now" "$(cat "$work/live-files/$folder/a.pdf" "$work/live-files/$folder/b.pdf" | tr '\n' ' ' | sed 's/ $//')" "a file that is there is not touched"

sql side -c "insert into public.\"__EFMigrationsHistory\" values ('20261229_Two')"
run report "$set_name" ada-moda
assert_contains "$output" "different migrations" "two schemas are not compared"
finish "one workspace back from a backup"
