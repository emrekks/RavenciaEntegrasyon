#!/usr/bin/env bash
# Read-only live checks for GitHub Actions (.github/actions/live-check, used by live-check.yml and ship.yml). It runs the
# server's read-only ravencia-ro requests through .claude/skills/prod-logs/run.sh and prod-sql/run.sh (RAVENCIA_SSH_KEY picks
# the key) and prints only what passes a strict pattern: container names, image tags, states, health, restart and error
# counts, error categories (logger class, exception type, job type) and the numbers of checked-in count queries.
# The repository is public, so its Actions logs are too: a log line, a message or a row value of the live server is never
# printed, whatever it holds (customer names, addresses, phones, order numbers, tokens). What does not match is counted as
# withheld, never shown.
#   live-check.sh status                         every container: image, state, health, restarts
#   live-check.sh images [--expect <sha>] [--tries N] [--deploy-verified]
#                                                the caddy, api and worker images; with --expect, waits until the release
#                                                runs the commit (ship.sh's rule: all three on it, or a web-only release on
#                                                caddy while api and worker keep their release; needs the git history);
#                                                --deploy-verified: the commit's Deploy run succeeded, so a read-only login
#                                                that never answers ends "live (deploy verified; ...)", not "not live yet"
#   live-check.sh errors [--since 30m]           Error and Fatal lines of api and worker: counts per service and category
#   live-check.sh tenancy [--since 24h]          which tenant isolation counters of api and worker saw something in the window, never how many
#   live-check.sh sql <name>                     .github/live-checks/<name>.sql, a reviewed query whose every value is a number
set -u
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
root="$(cd -- "$here/../.." && pwd -P)"
# shellcheck source=.github/ship/common.sh
source "$here/common.sh"
prod_logs="${LIVE_CHECK_PROD_LOGS:-$root/.claude/skills/prod-logs/run.sh}"
prod_sql="${LIVE_CHECK_PROD_SQL:-$root/.claude/skills/prod-sql/run.sh}"
queries="${LIVE_CHECK_QUERIES:-$root/.github/live-checks}"
api_contract="$root/tests/MarketplaceHub.Application.Tests/ApiContract/openapi.v1.json"

usage() { echo "usage: live-check.sh status | images [--expect <sha>] [--tries N] [--deploy-verified] | errors [--since 30m] | tenancy [--since 24h] | sql <name>" >&2; exit 2; }

# Runs a read; its output goes to a file that is parsed, never printed. A failed read prints its exit code only, and for ssh's
# own failure (255) the class of its error, never the text (ssh_class). A read that does not end within
# LIVE_CHECK_READ_TIMEOUT seconds (60) is stopped and counts as a failed try (a Ship run's Live step hung 44 min on one
# stalled ssh session, 21 Dec 2026); timeout ends its whole process group, the ssh with it. The failure's class goes to
# LIVE_CHECK_CLASS_FILE when set (images reads it across its command substitutions).
read_live() {
  local out="$1" code limit="${LIVE_CHECK_READ_TIMEOUT:-60}" err class
  shift
  err="$(mktemp)"
  timeout -k 5 "$limit" "$@" > "$out" 2>"$err"
  code=$?
  if ((code == 0)); then rm -f "$err"; return 0; fi
  if ((code == 124 || code == 137)); then
    class="read timeout"
    say "live check failed: the read-only request did not answer within $limit s"
  elif ((code == 255)); then
    class="$(ssh_class "$err")"
    say "live check failed: the read-only request exited with 255 ($class)"
  else
    class="exit $code"
    say "live check failed: the read-only request exited with $code"
  fi
  rm -f "$err"
  [[ -z "${LIVE_CHECK_CLASS_FILE:-}" ]] || printf '%s\n' "$class" > "$LIVE_CHECK_CLASS_FILE"
  return 1
}

# ssh_class <stderr file>: the class of an ssh failure (exit 255) from its error text. Only the class is printed: the text may
# hold the host, a user name or, from the server side, anything. The classes that say the connection never reached the
# server's sshd are "connection timed out", "connection refused", "no route to host" and "could not resolve".
ssh_class() {
  local err="$1"
  if grep -qE 'Host key verification failed|REMOTE HOST IDENTIFICATION HAS CHANGED|No [A-Za-z0-9-]+ host key is known' "$err"; then
    echo "host key verification failed"
  elif grep -qE 'Permission denied \(publickey' "$err"; then echo "permission denied (publickey)"
  elif grep -qE 'Could not resolve hostname|Name or service not known|Temporary failure in name resolution' "$err"; then
    echo "could not resolve"
  elif grep -qE 'Connection refused' "$err"; then echo "connection refused"
  elif grep -qE 'Connection timed out|Operation timed out|timed out during banner exchange' "$err"; then echo "connection timed out"
  elif grep -qE 'No route to host|Network is unreachable' "$err"; then echo "no route to host"
  else echo "other"; fi
}

image_ok() { [[ "$1" =~ ^[a-z0-9][a-z0-9._/-]{0,127}:[A-Za-z0-9][A-Za-z0-9._-]{0,127}$ ]]; }

status() {
  local out line name image state health restarts kept=0 withheld=0
  out="$(mktemp)"
  read_live "$out" bash "$prod_logs" status || { rm -f "$out"; return 1; }
  while IFS= read -r line; do
    # <name>  <image>  <state> <health>  started <time>  restarts <n> (readonly-entrypoint.sh status)
    if [[ "$line" =~ ^(marketplacehub-[a-z0-9-]{1,60})\ \ ([^ ]+)\ \ ([a-z]+)\ ?([a-z]*)\ \ started\ [0-9T:.Z+-]+\ \ restarts\ ([0-9]{1,6})$ ]]; then
      name="${BASH_REMATCH[1]}" image="${BASH_REMATCH[2]}" state="${BASH_REMATCH[3]}" health="${BASH_REMATCH[4]}" restarts="${BASH_REMATCH[5]}"
      image_ok "$image" || image="(withheld)"
      [[ "$state" =~ ^(created|restarting|running|removing|paused|exited|dead)$ ]] || state="(withheld)"
      [[ -z "$health" || "$health" =~ ^(starting|healthy|unhealthy)$ ]] || health="(withheld)"
      say "container=$name image=$image state=$state health=${health:--} restarts=$restarts"
      kept=$((kept + 1))
    elif [[ -n "$line" ]]; then
      withheld=$((withheld + 1))
    fi
  done < "$out"
  rm -f "$out"
  say "status: $kept container(s)$( ((withheld)) && echo ", $withheld unexpected line(s) withheld")"
  ((kept > 0))
}

# The three image lines (caddy, api, worker), space-joined; a line that is not image names is withheld.
images_line() {
  local out line found=() fields field ok
  out="$(mktemp)"
  read_live "$out" bash "$prod_logs" images || { rm -f "$out"; return 1; }
  while IFS= read -r line; do
    [[ -n "$line" ]] || continue
    ok=1
    IFS=, read -r -a fields <<<"$line"
    for field in "${fields[@]}"; do image_ok "$field" || ok=""; done
    if [[ -n "$ok" ]]; then found+=("$line"); else found+=("(withheld)"); fi
  done < "$out"
  rm -f "$out"
  printf '%s' "${found[*]}"
}

# all_on <field> <short sha>: every copy of a service (comma-joined) runs manual-<short sha>.
all_on() {
  local copies image
  [[ -n "$1" ]] || return 1
  IFS=, read -r -a copies <<<"$1"
  for image in "${copies[@]}"; do [[ "$image" == *":manual-$2" ]] || return 1; done
}

# same_image <api field> <worker field>: every copy of both services runs one and the same image.
same_image() {
  local copies image
  [[ -n "$1" && -n "$2" ]] || return 1
  IFS=, read -r -a copies <<<"$1,$2"
  for image in "${copies[@]}"; do [[ "$image" == "${copies[0]}" ]] || return 1; done
}

# release_live <full sha> <images>: ship.sh's is_live: caddy runs the commit, and api and worker too, or (a web-only
# release) every copy of them still runs one release whose distance to the commit is web-only (deploy/scripts/release-scope.sh).
release_live() {
  local full="$1" edge api worker app_full short="${1:0:12}"
  read -r edge api worker _ <<<"$2"
  all_on "$edge" "$short" || return 1
  all_on "$api" "$short" && all_on "$worker" "$short" && return 0
  [[ "$api" == marketplacehub-app:manual-* ]] && same_image "$api" "$worker" || return 1
  api="${api%%,*}"
  app_full="$(git rev-parse --verify --quiet "${api##*:manual-}^{commit}")" || return 1
  # shellcheck source=deploy/scripts/release-scope.sh
  source "$root/deploy/scripts/release-scope.sh"
  web_only_change "$app_full" "$full" && say "web-only release: api/worker keep ${api##*:manual-}"
}

# is_live <full sha> <images>: the release runs the commit, or a later main commit that carries it (a ship that came right
# after this one, whose Deploy replaced this one's): then that release must be live by the same rule.
is_live() {
  local full="$1" edge release rel_full
  read -r edge _ <<<"$2"
  release="${edge%%,*}"
  release="${release##*:manual-}"
  [[ "$release" =~ ^[0-9a-f]{12}$ ]] || return 1
  [[ "$release" == "${full:0:12}" ]] && { release_live "$full" "$2"; return; }
  rel_full="$(git rev-parse --verify --quiet "$release^{commit}")" \
    || { git fetch -q origin main 2>/dev/null; rel_full="$(git rev-parse --verify --quiet "$release^{commit}")"; } || return 1
  git merge-base --is-ancestor "$full" "$rel_full" 2>/dev/null || return 1
  release_live "$rel_full" "$2" && say "the release $release carries ${full:0:12}"
}

images() {
  local expect="" tries=1 images="" verified=""
  while (($#)); do
    case "$1" in
      --expect) expect="${2:-}"; shift 2 ;;
      --tries) tries="${2:-}"; shift 2 ;;
      --deploy-verified) verified=1; shift ;;
      *) usage ;;
    esac
  done
  [[ -z "$expect" ]] || valid_sha "$expect" || usage
  [[ "$tries" =~ ^[0-9]{1,4}$ ]] || usage
  if [[ -z "$expect" ]]; then
    images="$(images_line)" || return 1
    say "images: $images"
    return 0
  fi
  # The tries also share a time budget (tries x poll + one read's limit: 16 min by default), so reads that run into their
  # limit cannot stretch the wait past the step's own timeout (20 min); the first try always runs.
  # A runner whose path to the host is broken stays broken: some GitHub runners never get a TCP answer from the host's port 22
  # while others reach it at the same minute (Deploy hands such a round to a fresh runner, deploy.yml; a Ship run's Live step
  # failed all 30 tries with "connection timed out" on 21 Dec 2026 while the release was live). So after
  # LIVE_CHECK_GIVE_UP_AFTER (4) failed reads in a row of the same ssh class (exit 255; not "other"), the wait stops. When no read answered at all and the Deploy run of the commit succeeded (--deploy-verified: its server-side deploy
  # and its health check proved the release), the commit counts as live with the reason said; else it is not live.
  local poll="${LIVE_CHECK_POLL_SECONDS:-30}" n end class="" last="" same=0 answered="" give_up="${LIVE_CHECK_GIVE_UP_AFTER:-4}"
  local class_file seen=""
  class_file="$(mktemp)"
  end=$(($(date +%s) + tries * ${poll%.*} + ${LIVE_CHECK_READ_TIMEOUT:-60}))
  for ((n = 1; n <= tries; n++)); do
    : > "$class_file"
    if ! images="$(LIVE_CHECK_CLASS_FILE="$class_file" images_line)"; then
      # A failed read's line (its summary entry is already written) stays in the log even when a later try succeeds.
      [[ -n "$images" ]] && printf '%s\n' "$images"
      images=""
      class="$(head -n 1 "$class_file")"
      if [[ "$class" == "$last" ]]; then same=$((same + 1)); else same=1 last="$class"; fi
      if [[ -n "$class" && ! "$class" =~ ^(other|read\ timeout|exit\ [0-9]+)$ ]] && ((same >= give_up)); then
        say "live check: $same reads in a row failed ($class); this runner does not reach the server, the wait stops"
        break
      fi
    else
      answered=1 same=0 last="" seen="$images"
      if is_live "$expect" "$images"; then
        rm -f "$class_file"
        say "live: $images"
        return 0
      fi
    fi
    ((n < tries && $(date +%s) < end)) || break
    sleep "$poll"
  done
  rm -f "$class_file"
  if [[ -z "$answered" ]]; then
    if [[ -n "$verified" ]]; then
      say "live (deploy verified; read-only check unreachable: ${class:-other})"
      return 0
    fi
    say "not live yet: no answer (read-only check unreachable: ${class:-other})"
    return 1
  fi
  say "not live yet: ${seen:-no answer}"
  return 1
}

errors() {
  local since="30m" service out lines total cap=20000 count level source exception job route at words
  while (($#)); do
    case "$1" in --since) since="${2:-}"; shift 2 ;; *) usage ;; esac
  done
  [[ "$since" =~ ^[0-9]{1,4}[mhd]$ ]] || usage
  words="$(jq -c '[.paths | keys[] | split("/")[] | select(test("^[a-z][a-z0-9-]*$")) | {key: ., value: true}] | from_entries' "$api_contract" 2>/dev/null)" || words=""
  [[ -n "$words" ]] || words="{}"
  for service in api worker; do
    out="$(mktemp)"
    read_live "$out" bash "$prod_logs" logs "$service" --since "$since" --grep '"@l":"(Error|Fatal)"' --max "$cap" || { rm -f "$out"; return 1; }
    total="$(grep -c . "$out")"
    say "errors $service since $since: $total line(s)$( ((total >= cap)) && echo " (the read stops at $cap)")"
    # Each line: a docker timestamp and a Serilog compact JSON object. Only these fields are read, each kept only when it has
    # the shape of what it names; anything else becomes "-" or "other".
    lines="$(sed -E 's/^[^ {]+ //' "$out" | jq -R -r --argjson words "$words" '
      ((fromjson? | objects) // {}) as $e
      | [ ($e["@l"] // "-"),
          ($e.SourceContext // "-"),
          ((($e["@x"] // "") | tostring | capture("^(?<t>[A-Za-z_][A-Za-z0-9_.]*)") | .t)? // "-"),
          ($e.JobType // "-"),
          # The request of an unhandled exception: a segment that is no fixed word of the API contract becomes {}.
          ((if $e.Method and $e.Path then ($e.Method | tostring) + ":" + ($e.Path | tostring | split("/")
             | map(if . == "" or $words[.] then . else "{}" end) | join("/")) else "-" end)? // "-"),
          # The first method of the panel in the stack trace.
          ((($e["@x"] // "") | tostring | capture("\n +at (?<f>MarketplaceHub\\.[A-Za-z0-9_.]+)") | .f)? // "-") ]
      | map(tostring | if . == "" then "-" else . end) | @tsv' 2>/dev/null)"
    rm -f "$out"
    # A here-string of nothing is still one empty line, which would be counted as an error of its own.
    [[ -n "$lines" ]] || continue
    while IFS=$'\t' read -r count level source exception job route at; do
      [[ -n "$count" ]] || continue
      say "errors $service count=$count level=$level source=$source exception=$exception job=$job route=$route at=$at"
    done < <(while IFS=$'\t' read -r level source exception job route at; do
        [[ "$level" =~ ^(Error|Fatal)$ ]] || level=other
        [[ "$source" =~ ^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*){0,12}$ ]] || source=other
        [[ "$exception" =~ ^[A-Za-z_][A-Za-z0-9_.]*Exception$ ]] || exception=-
        [[ "$job" =~ ^[A-Z][A-Z0-9]*(_[A-Z0-9]+)+$ ]] || job=-
        [[ "$route" =~ ^[A-Z]{3,7}:(/([a-z][a-z0-9-]*|\{\})){1,12}$ ]] || route=-
        [[ "$at" =~ ^MarketplaceHub(\.+[A-Za-z_][A-Za-z0-9_]*){1,12}$ ]] || at=-
        printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$level" "$source" "$exception" "$job" "$route" "$at"
      done <<<"$lines" | sort | uniq -c | sort -rn | head -n 20 | sed -E 's/^ *([0-9]+) /\1\t/')
  done
}

# The panel's own tenant isolation counters (TenantIsolationChecks, StoreClaims): every line of the window from the journal, which
# keeps the containers before a deploy too. A process counts from its own start, so the highest value of a counter over the lines is
# 0 only when no line saw one. Printed: whether each counter saw one (none or seen, never how many), the modes, the times and the names
# of the counted methods.
tenancy() {
  local since="24h" service out fields lines first last cap=20000 path
  while (($#)); do
    case "$1" in --since) since="${2:-}"; shift 2 ;; *) usage ;; esac
  done
  [[ "$since" =~ ^[0-9]{1,4}[mhd]$ ]] || usage
  for service in api worker; do
    out="$(mktemp)"
    read_live "$out" bash "$prod_logs" journal "$service" --since "$since" --grep 'Tenant isolation checks since start|Store directory:' --max "$cap" || { rm -f "$out"; return 1; }
    fields="$(jq -R -n -r '
      def number: if type == "number" then floor else empty end;
      def moment: tostring | capture("^(?<t>[0-9-]{10}T[0-9:]{5})").t;
      [inputs | fromjson? | objects] as $all
      | [$all[] | select(has("WriteMode") and has("ScopeMode"))] as $checks
      | ([$checks[] | ."@t" | moment] | sort) as $times
      | "\($checks | length) \($times[0] // "-") \($times[-1] // "-")",
        (["WriteMode", "ScopeMode"][] as $mode | "\($mode)=\([$checks[] | .[$mode] | select(. == "shadow" or . == "enforce")] | unique | join(","))"),
        (["Rows", "Foreign", "Moved", "Registered", "Scoped", "Unscoped", "Failed"][] as $name | "\($name)=\([$checks[] | .[$name] | number] | max | if . == null then "-" elif . > 0 then "seen" else "none" end)"),
        "StoreClashes=\(if any($all[]; (has("WriteMode") | not) and has("ConnectionId")) then "seen" else "none" end)",
        ([$checks[] | (.List // "") | tostring | split(", ")[]
          | capture("^(?<path>(ForeignRow|MovedRow|UnscopedQuery) ([A-Za-z0-9_.@]{1,160}|\\(not named\\))) (?<count>[0-9]{1,12})$")]
          | group_by(.path) | map({path: .[0].path, count: (map(.count | tonumber) | max)}) | sort_by(-.count) | .[:40][] | "path\t\(.path)")' "$out" 2>/dev/null)"
    rm -f "$out"
    [[ -n "$fields" ]] || { say "tenancy $service: the answer could not be read"; return 1; }
    read -r lines first last <<<"$(head -n 1 <<<"$fields")"
    say "tenancy $service since $since: $( ((lines)) && echo read || echo "no line"), first $first, last $last (UTC)$( ((lines >= cap)) && echo " (the read stops at $cap)")"
    ((lines)) && say "tenancy $service: $(sed -n '2,$p' <<<"$fields" | grep -v '^path' | paste -sd ' ' -)"
    while IFS=$'\t' read -r _ path; do
      [[ -n "$path" ]] && say "tenancy $service path=$path"
    done < <(grep '^path' <<<"$fields")
  done
}

# A checked-in query: its name is a file of .github/live-checks (lower-case letters, digits and "-"), nothing else runs.
sql() {
  local name="${1:-}" file out line header="" values="" withheld=0 cells=() columns=() i
  [[ "$name" =~ ^[a-z0-9][a-z0-9-]{0,63}$ ]] || { say "sql: refused: not a checked-in query name"; return 2; }
  file="$queries/$name.sql"
  [[ -f "$file" ]] || { say "sql: refused: no checked-in query $name"; return 2; }
  out="$(mktemp)"
  read_live "$out" bash "$prod_sql" "$file" || { rm -f "$out"; return 1; }
  # psql's aligned table: BEGIN, the header, a rule, rows, "(n rows)", ROLLBACK. Every value must be a number.
  while IFS= read -r line; do
    if [[ -z "$line" || "$line" =~ ^(BEGIN|ROLLBACK)$ || "$line" =~ ^\([0-9]+\ rows?\)$ || "$line" =~ ^-+(\+-+)*$ ]]; then
      continue
    elif [[ -z "$header" && "$line" =~ ^\ *[a-z_][a-z0-9_]*(\ *\|\ *[a-z_][a-z0-9_]*)*\ *$ ]]; then
      header="$line"
    elif [[ -n "$header" && "$line" =~ ^\ *-?[0-9]+(\.[0-9]+)?(\ *\|\ *-?[0-9]+(\.[0-9]+)?)*\ *$ ]]; then
      values+="$line"$'\n'
    else
      withheld=$((withheld + 1))
    fi
  done < "$out"
  rm -f "$out"
  if ((withheld)) || [[ -z "$header" ]]; then
    say "sql $name: refused: the answer is not a table of numbers ($withheld line(s) withheld)"
    return 1
  fi
  IFS='|' read -r -a columns <<<"${header// /}"
  while IFS= read -r line; do
    [[ -n "$line" ]] || continue
    IFS='|' read -r -a cells <<<"${line// /}"
    for i in "${!columns[@]}"; do say "sql $name: ${columns[$i]}=${cells[$i]:-}"; done
  done <<<"$values"
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
  case "${1:-}" in
    status) status ;;
    images) shift; images "$@" ;;
    errors) shift; errors "$@" ;;
    tenancy) shift; tenancy "$@" ;;
    sql) sql "${2:-}" ;;
    *) usage ;;
  esac
fi
