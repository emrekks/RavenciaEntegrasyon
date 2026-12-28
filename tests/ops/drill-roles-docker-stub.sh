#!/usr/bin/env bash
# Helper of tests/ops/test-drill-owner-role.sh, installed there as "docker" ahead of PATH so the real
# deploy/backup/restore-drill.sh (--migration-only) and the real deploy/scripts/install-app-db-roles.sh run without Docker.
# Only the plumbing is replaced: the drill's database container is a throwaway PostgreSQL cluster the test started
# ($DRILL_PG_BIN, $DRILL_PG_PORT, superuser marketplacehub with $DRILL_SUPER_PASSWORD, scram over TCP like the real image),
# "docker exec ... psql" is that cluster's psql, the restore is the real pg_restore of $DRILL_DUMP, and the application
# image's "migrate" is psql running $DRILL_MIGRATION_SQL as whoever the connection file mounted at
# /run/secrets/app_db_connection names, with that file's password: a migration that needs more than its role may do fails
# here with the PostgreSQL error, as it does in production.
set -eu
export PGPASSWORD="$DRILL_SUPER_PASSWORD"
psql_bin="$DRILL_PG_BIN/psql"
native() { if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else printf '%s' "$1"; fi; }

case "$1" in
  container|network)
    # DRILL_STANDS: a container that is there already.
    case "$2" in inspect) [[ -n "${DRILL_STANDS:-}" && "$3" == "$DRILL_STANDS" ]] ;; create|rm) exit 0 ;; *) exit 2 ;; esac ;;
  volume)
    case "$2" in
      inspect) [[ "$3" == marketplacehub_backup_staging ]] ;;
      create|rm) exit 0 ;;
      *) exit 2 ;;
    esac ;;
  rm) [[ -z "${DRILL_REMOVED:-}" ]] || printf '%s\n' "${@:2}" >> "$DRILL_REMOVED"; exit 0 ;;
  inspect|logs) exit 0 ;;
  exec)
    shift
    [[ "$1" != -i ]] || shift
    shift # the container name
    case "$1" in
      printenv) echo marketplacehub ;;
      sh) exit 0 ;; # pg_isready and the "select 1" probe
      psql) shift; exec "$psql_bin" -h 127.0.0.1 -p "$DRILL_PG_PORT" "$@" ;;
      *) echo "drill stub: unexpected exec $*" >&2; exit 2 ;;
    esac ;;
  run)
    all="$*"
    if [[ "$all" == *"--entrypoint age "*" --decrypt "* ]]; then exec tail -c +23; fi # the test's escrow: age's header, then the plain tar
    if [[ "$all" == *"POSTGRES_PASSWORD_FILE"* || "$all" == *"sha256sum -c"* ]]; then exit 0; fi
    # --keep-open: the private files come back into their own volume.
    if [[ "$all" == *"tar -xzf private-volumes.tar.gz"* || "$all" == *"media-archive-restore.sh '"* ]]; then exit 0; fi
    if [[ "$all" == *"pg_restore --exit-on-error"* ]]; then
      exec "$DRILL_PG_BIN/pg_restore" --exit-on-error --no-owner -h 127.0.0.1 -p "$DRILL_PG_PORT" -U marketplacehub \
        -d marketplacehub "$(native "$DRILL_DUMP")"
    fi
    if [[ "$all" == *"api/MarketplaceHub.Api.dll migrate" ]]; then
      connection_file=""
      while (($#)); do
        case "$1" in
          -v) case "$2" in *:/run/secrets/app_db_connection:ro) connection_file="${2%%:/run/secrets/app_db_connection:ro}" ;; esac; shift 2 ;;
          *) shift ;;
        esac
      done
      [[ -n "$connection_file" && -s "$connection_file" ]] || { echo "drill stub: migrate got no connection file" >&2; exit 2; }
      field() { tr ';' '\n' < "$connection_file" | grep "^$1=" | cut -d= -f2-; }
      echo "migrate: logging in as $(field Username)"
      PGPASSWORD="$(field Password)" exec "$psql_bin" -X -q -h 127.0.0.1 -p "$DRILL_PG_PORT" -U "$(field Username)" -d marketplacehub \
        -v ON_ERROR_STOP=1 -f "$(native "$DRILL_MIGRATION_SQL")" 2>&1
    fi
    echo "drill stub: unexpected run $all" >&2
    exit 2 ;;
  *) echo "drill stub: unexpected docker $*" >&2; exit 2 ;;
esac
