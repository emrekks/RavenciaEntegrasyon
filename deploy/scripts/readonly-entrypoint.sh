#!/usr/bin/env bash
set -Eeuo pipefail

# Forced command of the read-only "ravencia-ro" login (Claude's /prod-sql, /prod-logs and the
# ship image check). Installed root-owned at /usr/local/bin/ravencia-ro by
# install-readonly-access.sh; the login's only sudo right is running this script as root.
# Nothing here changes the server: the accepted requests are
#   sql [-x]                                   SQL on stdin (at most 100 KiB), run as the read-only database role ravencia_ro
#                                              inside BEGIN READ ONLY ... ROLLBACK (rules at sql_skeleton below);
#                                              -x prints expanded rows
#   version                                    SHA-256 of this installed file, to compare with the repository's copy
#   status                                     image, state, health, start and restarts of every container
#   images                                     image of the running caddy, api and worker, one line each (ship.sh);
#                                              several running copies of a service: their images comma-joined
#   host [<since>]                             disk, load, memory, CPU (incl. steal), per-container CPU/memory/IO,
#                                              the health watch's last-run record (healthwatch.sh last.txt),
#                                              ravencia-* timers and journal, failed units, backup sets with sizes,
#                                              CrowdSec simulation/alerts/decisions/metrics
#   logs <service> <since> [<tail>|-] [<b64>|-] [<max>]
#                                              docker logs, optionally filtered by a base64 extended regex
#   errors <since>                             Error/Fatal lines of api and worker
#   journal <service> <since> [<b64>|-] [<max>]
#                                              journalctl of the service's containers (by name and Compose label) -o cat
#   logs and journal print the last <max> lines (default 400, at most 20000) of what matched.
#   top-queries [<limit>]                      the slowest statements by total time from pg_stat_statements
#                                              (says so when the extension is not installed; RUNBOOK §8)
# <service> is api, worker, caddy or postgres; <since> is like 30m, 2h or 2026-11-03T09:00:00.
# A leading "ravencia-ro" word is ignored, so the same request also works through a full shell
# (ssh ubuntu@host 'ravencia-ro status').

request="${SSH_ORIGINAL_COMMAND:-${1:-}}"
self=/usr/local/bin/ravencia-ro
if (( EUID != 0 )); then
  exec sudo -n "$self" "$request"
fi

read -r -a words <<<"$request"
[[ "${words[0]:-}" != ravencia-ro ]] || words=("${words[@]:1}")
verb="${words[0]:-}"

fail() { echo "ravencia-ro: $*" >&2; exit 2; }
service_arg() {
  case "${1:-}" in api|worker|caddy|postgres) printf '%s' "$1" ;; *) fail "service must be api, worker, caddy or postgres" ;; esac
}
since_arg() {
  [[ "${1:-}" =~ ^[0-9]{1,6}[smhd]$ || "${1:-}" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}([T\ ][0-9]{2}:[0-9]{2}(:[0-9]{2})?)?Z?$ ]] || fail "bad since: ${1:-}"
  # docker logs takes Go durations, which have no days.
  if [[ "$1" =~ ^([0-9]+)d$ ]]; then printf '%sh' "$(( 10#${BASH_REMATCH[1]} * 24 ))"; else printf '%s' "$1"; fi
}
pattern_arg() {
  local decoded
  [[ -z "${1:-}" || "$1" == - ]] && return 0
  [[ "$1" =~ ^[A-Za-z0-9+/=]+$ ]] || fail "pattern must be base64"
  decoded="$(printf '%s' "$1" | base64 -d 2>/dev/null)" || fail "pattern must be base64"
  (( $(printf '%s' "$decoded" | wc -c) <= 500 )) || fail "the pattern is longer than 500 bytes"
  printf '%s' "$decoded"
}
# A service's containers are found by their Compose labels, never by the -1 name: a release that runs two api copies
# side by side (docs/RUNBOOK-GERI-ALMA.md section 10) names the new one marketplacehub-api-<n>. With one container each
# of these answers exactly what the fixed -1 name did.
service_containers() {
  docker ps -a --filter label=com.docker.compose.project=marketplacehub --filter "label=com.docker.compose.service=$1" \
    --format '{{.State}} {{.Names}}' | sort -k1,1r | cut -d' ' -f2
}
running_containers() {
  docker ps --filter label=com.docker.compose.project=marketplacehub --filter "label=com.docker.compose.service=$1" \
    --format '{{.Names}}' | sort
}
# Logs of every container of a service (running ones first); several copies are merged by their timestamps.
service_logs() {
  local service="$1" container
  shift
  local -a containers=()
  mapfile -t containers < <(service_containers "$service")
  (( ${#containers[@]} > 0 )) || fail "no container of service $service"
  if (( ${#containers[@]} == 1 )); then
    docker logs "$@" "${containers[0]}" 2>&1
  else
    for container in "${containers[@]}"; do docker logs "$@" "$container" 2>&1; done | sort -s -k1,1
  fi
}
# A pattern runs here on the host, so it gets 60 seconds and 1 GiB of memory (nested
# repeats of 28 bytes ask for many). No match is an answer; a pattern that ran out of time or is no
# regular expression fails, it does not read as "nothing found".
filter() {
  local status=0
  [[ -n "$1" ]] || { cat; return; }
  (ulimit -v 1048576; exec timeout 60 grep -E -i -- "$1") || status=$?
  case "$status" in
    0|1) ;;
    124) fail "the pattern took longer than 60 seconds: narrow the time or simplify it" ;;
    2) fail "the pattern is not a valid extended regex, or too complex for the 1 GiB of memory it gets" ;;
    *) fail "the pattern search failed (exit $status)" ;;
  esac
}
# How many of the matched lines are printed (the last ones): 400 unless asked, never more than 20000 (a day of the
# Caddy access log is ~10000 lines; counting it needs them all).
max_arg() {
  local max="${1:-400}"
  [[ "$max" =~ ^[0-9]{1,5}$ ]] || fail "max lines must be 1-20000"
  max=$(( 10#$max ))
  (( max >= 1 && max <= 20000 )) || fail "max lines must be 1-20000"
  printf '%s' "$max"
}

# psql as the read-only database role (install-readonly-db-role.sh), the real boundary: a non-superuser with SELECT on the
# application's tables except their secret columns, default_transaction_read_only=on, a 60 s statement_timeout and a 120 s
# transaction_timeout (PostgreSQL 17+; the statement limit starts anew for every statement of a request); it can
# not write a table, run COPY ... TO PROGRAM or read server files. psql itself runs as the container's "nobody", not as
# the root that `docker exec` gives by default (the postgres service sets no user), so nothing it starts could read the
# data directory or the files only root may read. That is no boundary against a shell: the socket trusts local logins, the
# superuser's too (pg_hba "local ... trust"), so no text may ever reach a shell in there. The caller passes the SQL with -c, never on stdin: psql hands a -c text that does not start with a
# backslash to the server as it is, without looking for meta-commands, backquotes (a shell) or :variables in it.
# "timeout" ends psql inside the container: PostgreSQL applies neither of its limits while it waits for a client that does
# not read, so a caller who keeps the connection open and reads nothing would hold the transaction and its locks for good.
psql_ro() {
  local db status=0
  db="$(docker exec marketplacehub-postgres-1 printenv POSTGRES_DB)"
  docker exec -u nobody -e PGOPTIONS="-c default_transaction_read_only=on -c statement_timeout=60000 -c transaction_timeout=120000" \
    marketplacehub-postgres-1 timeout -k 5 130 psql -U ravencia_ro -d "$db" -X -v ON_ERROR_STOP=1 -v FETCH_COUNT=100 -P pager=off "$@" || status=$?
  if (( status == 124 || status == 137 )); then echo "ravencia-ro: psql was ended after 130 seconds, the answer is not complete" >&2; fi
  return "$status"
}
# The first 8 MiB of an answer; a longer one ends there (one byte later) with a message and exit code 3, never silently.
# One head reads it and what it let through is counted: a second head after it would miss what the first read ahead.
# The count travels on descriptors, not through /dev/fd, which cannot be opened when the login's output is a socket. psql reads the
# rows in portions (FETCH_COUNT above), so a huge answer fills neither its memory, which counts towards the database
# container's, nor the caller's disk.
answer_limit=$(( 8 * 1024 * 1024 ))
capped_answer() {
  local size
  { size="$({ head -c "$(( answer_limit + 1 ))" | tee >(wc -c >&3) >&4; } 3>&1)"; } 4>&1
  (( size <= answer_limit )) || { printf '\nravencia-ro: the answer is cut at 8 MiB: ask for fewer rows or columns, or for counts\n' >&2; exit 3; }
}
# The structure of the SQL on stdin, one line per statement: string literals emptied, quoted identifiers kept as "_name_",
# "--" comments dropped, line ends turned into spaces, ";" into a line end. What would need more of PostgreSQL's lexer
# to follow is refused: block comments, "$" outside quotes (dollar quoting), U&'' and U&"", an unclosed quote. Backslashes are
# refused before this, so E'' strings end where plain ones do. On a refusal prints the reason and returns 3.
sql_skeleton() {
  awk -v q="'" '
    function refuse(reason) { printf "\n%s", reason; refused = 1; exit 3 }
    {
      line = $0; n = length(line)
      for (i = 1; i <= n; i++) {
        c = substr(line, i, 1); two = substr(line, i, 2)
        if (state == q) { if (c == q) { state = ""; printf "%s", q } }
        else if (state == "\"") {
          if (c == "\"") { state = ""; printf "_\"" } else printf "%s", (c ~ /[A-Za-z0-9_]/ ? c : "_")
        }
        else if (two == "--") break
        else if (two == "/*") refuse("block comments are not allowed")
        else if (c == "$") refuse("\"$\" is allowed only inside quotes (no dollar quoting)")
        else if (tolower(two) == "u&" && substr(line, i + 2, 1) ~ /["\047]/) refuse("U& strings and identifiers are not allowed")
        else if (c == q) { state = q; printf "%s", q }
        else if (c == "\"") { state = c; printf "\"_" }
        else if (c == ";") printf "\n"
        else printf "%s", c
      }
      if (state == "") printf " "
    }
    END { if (!refused && state != "") refuse("unclosed quote") }
  '
}

# The names called as a function in the skeleton on stdin (a name before "("), one per line, lower case and without quotes,
# so every spelling (pg_sleep(, "pg_sleep" (, pg_catalog.pg_sleep() reads the same. Keywords before a "(" come out too.
called_names() {
  { grep -oE '[A-Za-z0-9_]+"?[[:space:]]*\(' || (( $? == 1 )); } \
    | sed -E 's/[[:space:]]*\($//; s/^_(.*)_"$/\1/' | tr '[:upper:]' '[:lower:]' | sort -u
}
# The names after a "." in the skeleton on stdin, written the same way. PostgreSQL reads (value).name, and alias.name of a
# whole row, as the call name(value) when there is no such column, so each of them may be a call: SELECT (50::float8).pg_sleep.
dotted_names() {
  { grep -oE '\.[[:space:]]*"?[A-Za-z0-9_]+"?' || (( $? == 1 )); } \
    | sed -E 's/^\.[[:space:]]*//; s/^"_(.*)_"$/\1/' | tr '[:upper:]' '[:lower:]' | sort -u
}
# PostgreSQL's pg_ functions that only read, one extended regex. A pg_ function outside this list is refused: that is where
# the ones live that wait (pg_sleep, pg_advisory_lock), signal, write or read server files.
pg_read_functions='pg_(get|stat_get|partition|control|timezone|current_wal|last|snapshot|available)_[a-z0-9_]+'
pg_read_functions+='|pg_[a-z_]+_(is_visible|has_property)|pg_(database|tablespace|relation|table|indexes|total_relation|column)_size'
pg_read_functions+='|pg_size_(pretty|bytes)|pg_(typeof|basetype|lsn|has_role|trigger_depth|my_temp_schema|is_other_temp_schema)'
pg_read_functions+='|pg_(backend_pid|blocking_pids|safe_snapshot_blocking_pids|lock_status|postmaster_start_time|conf_load_time|jit_available)'
pg_read_functions+='|pg_(is_in_recovery|is_wal_replay_paused|wal_lsn_diff|walfile_name|walfile_name_offset|split_walfile_name)'
pg_read_functions+='|pg_(current_snapshot|current_xact_id_if_assigned|visible_in_snapshot|xact_status|xact_commit_timestamp)'
pg_read_functions+='|pg_(describe_object|identify_object|identify_object_as_address|collation_for|encoding_to_char|char_to_encoding|client_encoding)'
pg_read_functions+='|pg_(column_compression|column_toast_chunk_id|column_is_updatable|relation_(filenode|filepath|is_updatable|is_publishable))'
pg_read_functions+='|pg_(sequence_last_value|sequence_parameters|options_to_table|tablespace_databases|tablespace_location|mcv_list_items)'
pg_read_functions+='|pg_(input_is_valid|input_error_info|show_all_settings|settings_get_flags|notification_queue_usage|stat_statements|stat_statements_info)'
# The other functions with side effects (sequences, settings, large objects, index maintenance, other databases) and the
# ones that run SQL given as text, which these checks would not see.
effect_functions='set_config|setval|nextval|lo_[a-z0-9_]+|loread|lowrite|dblink[a-z0-9_]*|binary_upgrade_[a-z_]+|brin_[a-z_]+|gin_[a-z_]+|txid_current'
effect_functions+='|(query|table|schema|database|cursor)_to_xml[a-z_]*|ts_stat|ts_rewrite|xpath_table|crosstab[a-z0-9_]*|connectby'
# The catalog's own tables and views (PostgreSQL 18), which may follow a "." without being a call; no function that waits or
# writes has one of these names.
pg_relations='pg_(aggregate|aios|am|amop|amproc|attrdef|attribute|auth_members|authid|available_extensions|available_extension_versions'
pg_relations+='|backend_memory_contexts|cast|class|collation|config|constraint|conversion|cursors|database|db_role_setting|default_acl|depend'
pg_relations+='|description|enum|event_trigger|extension|file_settings|foreign_(data_wrapper|server|table)|group|hba_file_rules|ident_file_mappings'
pg_relations+='|index|indexes|inherits|init_privs|language|largeobject|largeobject_metadata|locks|matviews|namespace|opclass|operator|opfamily'
pg_relations+='|parameter_acl|partitioned_table|policies|policy|prepared_statements|prepared_xacts|proc|publication|publication_(namespace|rel|tables)'
pg_relations+='|range|replication_origin|replication_origin_status|replication_slots|rewrite|roles|rules|seclabel|seclabels|sequence|sequences|settings'
pg_relations+='|shadow|shdepend|shdescription|shmem_allocations|shmem_allocations_numa|shseclabel|stat_(activity|archiver|bgwriter|checkpointer|database'
pg_relations+='|database_conflicts|gssapi|io|recovery_prefetch|replication|replication_slots|slru|ssl|subscription|subscription_stats|wal|wal_receiver)'
pg_relations+='|stat_progress_(analyze|basebackup|cluster|copy|create_index|vacuum)|stat_(xact_)?(all|sys|user)_(tables|indexes|functions)'
pg_relations+='|statio_(all|sys|user)_(tables|indexes|sequences)|statistic|statistic_ext|statistic_ext_data|stats|stats_ext|stats_ext_exprs'
pg_relations+='|subscription|subscription_rel|tables|tablespace|timezone_abbrevs|timezone_names|transform|trigger|ts_(config|config_map|dict|parser|template)'
pg_relations+='|type|user|user_mapping|user_mappings|username|views|wait_events)'
# What an EXPLAIN statement of the skeleton explains, without the EXPLAIN, its options and opening parentheses.
explained() {
  local rest="${1:7}"
  local options='^[[:space:]]*\([[:space:]]*(analy[sz]e|verbose|costs|settings|generic_plan|buffers|serialize|wal|timing|summary|memory|format)([^A-Za-z0-9_()][^()]*)?\)'
  local flags='^([[:space:]]*(analy[sz]e|verbose))+'
  rest="${rest,,}"
  if [[ "$rest" =~ $options || "$rest" =~ $flags ]]; then rest="${rest:${#BASH_REMATCH[0]}}"; fi
  printf '%s' "${rest#"${rest%%[^[:space:](]*}"}"
}

case "$verb" in
  sql)
    expanded=()
    if [[ "${words[1]:-}" == -x ]]; then expanded=(-x); fi
    (( ${#words[@]} == 1 + ${#expanded[@]} )) || fail "usage: sql [-x] (statements on stdin)"
    # Bytes, not letters of the caller's locale, in every check below.
    export LC_ALL=C
    # One argument of a process holds at most 128 KiB; a longer request is refused, never cut (the closing "." keeps
    # trailing line ends in the count). A carriage return ends a "--" comment for PostgreSQL, so it becomes a line end.
    sql="$(head -c 102401 | tr '\r\000' '\n\001'; printf .)"
    sql="${sql%.}"
    (( ${#sql} <= 102400 )) || fail "the request is larger than 100 KiB"
    [[ "$sql" != *$'\001'* ]] || fail "NUL bytes are not allowed"
    # The database role is the boundary (psql_ro). These checks are a second layer that keeps mistakes, and any way out of
    # the read-only transaction, from reaching the server:
    #  - no backslash and no backquote anywhere: neither a psql meta-command nor an escape;
    #  - every statement, the last one without ";" too, starts with SELECT, WITH, VALUES, TABLE, EXPLAIN or SHOW, so
    #    COMMIT, ROLLBACK, END, ABORT, BEGIN, START, SET, RESET, DO, COPY ... are refused wherever they start one;
    #  - EXPLAIN explains one of these reads (EXPLAIN ANALYZE runs what it explains: EXECUTE, REFRESH ...);
    #  - no writing or locking word inside a statement (WITH ... AS (INSERT ...), SELECT ... INTO, EXPLAIN ANALYZE DELETE, FOR SHARE);
    #  - no function with side effects or that waits: of the pg_ functions only pg_read_functions, none of effect_functions,
    #    and no function of the application's own schemas (integration.take_rate_token writes). A name after a "." counts as
    #    a call too, unless it is a table or view of the catalog.
    [[ "$sql" != *\\* ]] || fail "backslashes are not allowed (no psql commands: use sql -x for expanded rows and SELECT 'label' for a label; write [0-9] for a digit)"
    [[ "$sql" != *\`* ]] || fail "backquotes are not allowed"
    skeleton="$(sql_skeleton <<<"$sql")" || fail "${skeleton##*$'\n'}"
    # The skeleton goes to grep as a here-string, never through a pipe: a writer killed by grep leaving at its first match
    # would, under pipefail, read as "no match" and skip this check for a request larger than the pipe.
    calls="$(called_names <<<"$skeleton")" || fail "the functions of the request could not be read"
    dotted="$(dotted_names <<<"$skeleton")" || fail "the functions of the request could not be read"
    while IFS= read -r name; do
      [[ "$name" =~ ^($effect_functions)$ || ( "$name" == pg_* && ! "$name" =~ ^($pg_read_functions)$ ) ]] || continue
      fail "server functions with side effects are not allowed, nor ones that wait (got: $name)"
    done <<<"$calls"
    while IFS= read -r name; do
      [[ "$name" =~ ^($effect_functions)$ || ( "$name" == pg_* && ! "$name" =~ ^($pg_read_functions|$pg_relations)$ ) ]] || continue
      fail "server functions with side effects are not allowed, nor ones that wait (got: .$name, which calls $name)"
    done <<<"$dotted"
    schemas="$({ grep -oE '[A-Za-z0-9_]+"?[[:space:]]*\.[[:space:]]*"?[A-Za-z0-9_]+"?[[:space:]]*\(' <<<"$skeleton" || (( $? == 1 )); } \
      | sed -E 's/"?[[:space:]]*\..*//' | tr '[:upper:]' '[:lower:]' | sort -u)" || fail "the functions of the request could not be read"
    while IFS= read -r name; do
      case "$name" in ''|pg_catalog|_pg_catalog_|public|_public_|information_schema|_information_schema_) ;;
        *) fail "functions of a schema other than pg_catalog and public are not allowed" ;;
      esac
    done <<<"$schemas"
    statements=0
    while IFS= read -r statement; do
      statement="${statement#"${statement%%[![:space:]]*}"}"
      [[ -n "$statement" ]] || continue
      statement="${statement#"${statement%%[^[:space:](]*}"}"
      first="${statement%%[^A-Za-z]*}"
      if [[ "${first,,}" == explain ]]; then
        inner="$(explained "$statement")"
        inner="${inner%%[^a-z]*}"
        case "$inner" in
          select|with|values|table) ;;
          *) fail "EXPLAIN takes only a SELECT, WITH, VALUES or TABLE statement (got: ${inner:-?})" ;;
        esac
      fi
      case "${first,,}" in
        select|with|values|table|explain|show) statements=$(( statements + 1 )) ;;
        *) fail "only SELECT, WITH, VALUES, TABLE, EXPLAIN and SHOW statements are allowed (got: ${first:-?})" ;;
      esac
    done <<<"$skeleton"
    (( statements > 0 )) || fail "no statement on stdin"
    if grep -qiE '(^|[^A-Za-z0-9_])(insert|update|delete|merge|into|create|for[[:space:]]+(key[[:space:]]+)?share)([^A-Za-z0-9_]|$)' <<<"$skeleton"; then
      fail "INSERT, UPDATE, DELETE, MERGE, INTO, CREATE and FOR SHARE are not allowed inside a statement (quote a column or alias of that name)"
    fi
    psql_ro "${expanded[@]}" -c "$(printf 'BEGIN READ ONLY;\n%s\n;\nROLLBACK;' "${sql%$'\n'}")" | capped_answer
    ;;
  version)
    (( ${#words[@]} == 1 )) || fail "usage: version"
    sha256sum -- "$self"
    ;;
  status)
    (( ${#words[@]} == 1 )) || fail "usage: status"
    docker ps -a --filter name=marketplacehub- --format '{{.Names}}' | sort | while read -r container; do
      docker inspect -f '{{.Name}}  {{.Config.Image}}  {{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{end}}  started {{.State.StartedAt}}  restarts {{.RestartCount}}' "$container"
    done | sed 's#^/##'
    ;;
  images)
    (( ${#words[@]} == 1 )) || fail "usage: images"
    # One line per service: its image; when several copies run (a rollover under way) their images, comma-joined, so
    # ship.sh's is_live can require every copy to run the new release. One copy prints exactly the bare image.
    for service in caddy api worker; do
      mapfile -t names < <(running_containers "$service")
      (( ${#names[@]} > 0 )) || continue
      docker inspect -f '{{.Config.Image}}' "${names[@]}" | paste -sd, -
    done
    ;;
  logs)
    (( ${#words[@]} >= 3 && ${#words[@]} <= 6 )) || fail "usage: logs <service> <since> [<tail>|-] [<base64 regex>|-] [<max lines>]"
    service="$(service_arg "${words[1]}")"
    since="$(since_arg "${words[2]}")"
    tail_n="${words[3]:--}"
    [[ "$tail_n" == - || "$tail_n" =~ ^[0-9]{1,6}$ ]] || fail "bad tail: $tail_n"
    pattern="$(pattern_arg "${words[4]:-}")"
    max="$(max_arg "${words[5]:-}")"
    args=(--timestamps --since "$since")
    [[ "$tail_n" == - ]] || args+=(--tail "$tail_n")
    service_logs "$service" "${args[@]}" | filter "$pattern" | tail -n "$max"
    ;;
  errors)
    (( ${#words[@]} == 2 )) || fail "usage: errors <since>"
    since="$(since_arg "${words[1]}")"
    for service in api worker; do
      echo "== $service"
      service_logs "$service" --timestamps --since "$since" \
        | grep -E '"@l":"(Error|Fatal)"' | cut -c1-500 | tail -n 80 || true
    done
    ;;
  journal)
    (( ${#words[@]} >= 3 && ${#words[@]} <= 5 )) || fail "usage: journal <service> <since> [<base64 regex>|-] [<max lines>]"
    service="$(service_arg "${words[1]}")"
    since="$(since_arg "${words[2]}")"
    pattern="$(pattern_arg "${words[3]:-}")"
    max="$(max_arg "${words[4]:-}")"
    [[ "$since" =~ ^[0-9]+[smhd]$ ]] && since="-$since"
    # Entries of every container the service had: the -1 name (also what entries from before a rollover carry), the
    # current names and, ORed in with "+", the Compose service field that compose.production.yaml's journald "labels"
    # option adds to the api's entries.
    fields=("CONTAINER_NAME=marketplacehub-$service-1")
    while read -r container; do
      [[ -z "$container" || "$container" == "marketplacehub-$service-1" ]] || fields+=("CONTAINER_NAME=$container")
    done < <(service_containers "$service")
    journalctl --no-pager -o cat --since "${since/T/ }" "${fields[@]}" + "COM_DOCKER_COMPOSE_SERVICE=$service" | filter "$pattern" | tail -n "$max"
    ;;
  host)
    (( ${#words[@]} == 1 || ${#words[@]} == 2 )) || fail "usage: host [<since>]"
    since="$(since_arg "${words[1]:-6h}")"
    [[ "$since" =~ ^[0-9]+[smh]$ ]] && since="-$since"
    echo "== disk"
    df -h / /var/lib/docker 2>/dev/null | awk '!seen[$0]++'
    echo "== load and memory"
    uptime
    free -m
    # The CPU line splits user, system, I/O wait and steal (time the VPS host gave to other guests).
    top -b -n 1 | sed -n 1,5p
    echo "== containers (CPU, memory, network and block IO, processes)"
    mapfile -t containers < <(docker ps --filter name=marketplacehub- --format '{{.Names}}' | sort)
    if (( ${#containers[@]} > 0 )); then
      docker stats --no-stream --format 'table {{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}\t{{.MemPerc}}\t{{.NetIO}}\t{{.BlockIO}}\t{{.PIDs}}' "${containers[@]}"
    fi
    echo "== ravencia timers"
    systemctl list-timers --all --no-pager 'ravencia-*' | sed -n 1,20p
    echo "== failed units"
    systemctl --failed --no-pager --no-legend || true
    # The health watch's record of its last run (healthwatch.sh write_last): the one place a problem stays visible while no
    # alert channel is configured.
    echo "== healthwatch (last run)"
    cat -- /var/lib/ravencia-healthwatch/last.txt 2>/dev/null || echo "no record yet"
    echo "== ravencia unit journal since ${since/T/ }"
    journalctl --no-pager -o short-iso --since "${since/T/ }" -u 'ravencia-*' | grep -vE ' (sudo|sudo-rs)\[| pam_unix\(' | tail -n 150 || true
    echo "== backup sets"
    mountpoint="$(docker volume inspect --format '{{.Mountpoint}}' marketplacehub_backup_staging 2>/dev/null || true)"
    if [[ -n "$mountpoint" ]]; then
      find "$mountpoint" -mindepth 1 -maxdepth 1 -type d -name '????????T??????Z' -print0 | sort -z \
        | xargs -0 -r du -sh | sed "s#$mountpoint/##"
    fi
    if command -v cscli >/dev/null; then
      echo "== crowdsec"
      cscli simulation status 2>/dev/null || true
      cscli alerts list --limit 20 2>/dev/null || true
      cscli decisions list 2>/dev/null | head -n 30 || true
      cscli metrics show acquisition 2>/dev/null || true
    fi
    ;;
  top-queries)
    (( ${#words[@]} == 1 || ${#words[@]} == 2 )) || fail "usage: top-queries [<limit>]"
    limit="${words[1]:-20}"
    [[ "$limit" =~ ^[0-9]{1,3}$ ]] || fail "limit must be 1-100"
    limit=$(( 10#$limit ))
    if (( limit < 1 || limit > 100 )); then fail "limit must be 1-100"; fi
    installed="$(psql_ro -At -c "SELECT count(*) FROM pg_extension WHERE extname = 'pg_stat_statements'")"
    if [[ "$installed" != 1 ]]; then
      echo "pg_stat_statements is not installed (docs/RUNBOOK-GERI-ALMA.md section 8: shared_preload_libraries, then CREATE EXTENSION as the superuser)."
      exit 0
    fi
    # Query texts of other roles need pg_read_all_stats; without it they read "<insufficient privilege>".
    psql_ro -c "BEGIN READ ONLY;
SELECT calls, round(total_exec_time) AS total_ms, round(mean_exec_time::numeric, 1) AS mean_ms, rows,
       left(regexp_replace(query, '[[:space:]]+', ' ', 'g'), 300) AS query
FROM pg_stat_statements ORDER BY total_exec_time DESC LIMIT $limit;
ROLLBACK;"
    ;;
  *)
    fail "allowed requests: sql [-x] | version | status | images | host [<since>] | logs <service> <since> [<tail>|-] [<base64 regex>] | errors <since> | journal <service> <since> [<base64 regex>] | top-queries [<limit>]"
    ;;
esac
