#!/usr/bin/env bash
# Read-only live checks for GitHub Actions (.github/actions/live-check, used by live-check.yml and ship.yml). It runs the
# server's read-only ravencia-ro requests through .claude/skills/prod-logs/run.sh and prod-sql/run.sh (RAVENCIA_SSH_KEY picks
# the key) and prints only what passes a strict pattern: container names, image tags, states, health, restart and error
# counts, error categories (logger class, exception type, job type) and the numbers of checked-in count queries.
# The repository is public, so its Actions logs are too: a log line, a message or a row value of the live server is never
# printed, whatever it holds (customer names, addresses, phones, order numbers, tokens). What does not match is counted as
# withheld, never shown.
#   live-check.sh status                         every container: image, state, health, restarts
#   live-check.sh images [--expect <sha>] [--tries N]
#                                                the caddy, api and worker images; with --expect, waits until the release
#                                                runs the commit (ship.sh's rule: all three on it, or a web-only release on
#                                                caddy while api and worker keep their release; needs the git history)
#   live-check.sh errors [--since 30m]           Error and Fatal lines of api and worker: counts per service and category
#   live-check.sh sql <name>                     .github/live-checks/<name>.sql, a reviewed query whose every value is a number
set -u
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
root="$(cd -- "$here/../.." && pwd -P)"
# shellcheck source=.github/ship/common.sh
source "$here/common.sh"
prod_logs="${LIVE_CHECK_PROD_LOGS:-$root/.claude/skills/prod-logs/run.sh}"
prod_sql="${LIVE_CHECK_PROD_SQL:-$root/.claude/skills/prod-sql/run.sh}"
queries="${LIVE_CHECK_QUERIES:-$root/.github/live-checks}"

usage() { echo "usage: live-check.sh status | images [--expect <sha>] [--tries N] | errors [--since 30m] | sql <name>" >&2; exit 2; }

# Runs a read; its output goes to a file that is parsed, never printed. A failed read prints its exit code only. A read
# that does not end within LIVE_CHECK_READ_TIMEOUT seconds (60) is stopped and counts as a failed try (a Ship run's Live step
# hung 44 min on one stalled ssh session, 21 Dec 2026); timeout ends its whole process group, the ssh with it.
read_live() {
  local out="$1" code limit="${LIVE_CHECK_READ_TIMEOUT:-60}"
  shift
  timeout -k 5 "$limit" "$@" > "$out" 2>/dev/null
  code=$?
  ((code == 0)) && return 0
  if ((code == 124 || code == 137)); then say "live check failed: the read-only request did not answer within $limit s"
  else say "live check failed: the read-only request exited with $code"; fi
  return 1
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

# release_live <full sha> <images>: ship.sh's is_live: caddy runs the commit, and api and worker too, or (a web-only
# release) they still run one release whose distance to the commit is web-only (deploy/scripts/release-scope.sh).
release_live() {
  local full="$1" edge api worker app_full short="${1:0:12}"
  read -r edge api worker _ <<<"$2"
  all_on "$edge" "$short" || return 1
  all_on "$api" "$short" && all_on "$worker" "$short" && return 0
  [[ "$api" == marketplacehub-app:manual-* && "$api" != *,* && "$api" == "$worker" ]] || return 1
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
  local expect="" tries=1 images=""
  while (($#)); do
    case "$1" in
      --expect) expect="${2:-}"; shift 2 ;;
      --tries) tries="${2:-}"; shift 2 ;;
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
  local poll="${LIVE_CHECK_POLL_SECONDS:-30}" n end
  end=$(($(date +%s) + tries * ${poll%.*} + ${LIVE_CHECK_READ_TIMEOUT:-60}))
  for ((n = 1; n <= tries; n++)); do
    if ! images="$(images_line)"; then
      # A failed read's line (its summary entry is already written) stays in the log even when a later try succeeds.
      [[ -n "$images" ]] && printf '%s\n' "$images"
    elif is_live "$expect" "$images"; then
      say "live: $images"
      return 0
    fi
    ((n < tries && $(date +%s) < end)) || break
    sleep "$poll"
  done
  say "not live yet: ${images:-no answer}"
  return 1
}

errors() {
  local since="30m" service out lines total cap=20000 count level source exception job
  while (($#)); do
    case "$1" in --since) since="${2:-}"; shift 2 ;; *) usage ;; esac
  done
  [[ "$since" =~ ^[0-9]{1,4}[mhd]$ ]] || usage
  for service in api worker; do
    out="$(mktemp)"
    read_live "$out" bash "$prod_logs" logs "$service" --since "$since" --grep '"@l":"(Error|Fatal)"' --max "$cap" || { rm -f "$out"; return 1; }
    total="$(grep -c . "$out")"
    say "errors $service since $since: $total line(s)$( ((total >= cap)) && echo " (the read stops at $cap)")"
    # Each line: a docker timestamp and a Serilog compact JSON object. Only four fields are read, each kept only when it has
    # the shape of what it names; anything else becomes "-" or "other".
    lines="$(sed -E 's/^[^ {]+ //' "$out" | jq -R -r '
      ((fromjson? | objects) // {}) as $e
      | [ ($e["@l"] // "-"),
          ($e.SourceContext // "-"),
          ((($e["@x"] // "") | tostring | capture("^(?<t>[A-Za-z_][A-Za-z0-9_.]*)") | .t)? // "-"),
          ($e.JobType // "-") ]
      | map(tostring | if . == "" then "-" else . end) | @tsv' 2>/dev/null)"
    rm -f "$out"
    while IFS=$'\t' read -r count level source exception job; do
      [[ -n "$count" ]] || continue
      say "errors $service count=$count level=$level source=$source exception=$exception job=$job"
    done < <(while IFS=$'\t' read -r level source exception job; do
        [[ "$level" =~ ^(Error|Fatal)$ ]] || level=other
        [[ "$source" =~ ^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*){0,12}$ ]] || source=other
        [[ "$exception" =~ ^[A-Za-z_][A-Za-z0-9_.]*Exception$ ]] || exception=-
        [[ "$job" =~ ^[A-Z][A-Z0-9]*(_[A-Z0-9]+)+$ ]] || job=-
        printf '%s\t%s\t%s\t%s\n' "$level" "$source" "$exception" "$job"
      done <<<"$lines" | sort | uniq -c | sort -rn | head -n 20 | sed -E 's/^ *([0-9]+) /\1\t/')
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
    sql) sql "${2:-}" ;;
    *) usage ;;
  esac
fi
