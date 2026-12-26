#!/usr/bin/env bash
# A fake `gh api` for the Ship workflow's script tests (tests/ops/test-ship-actions-*.sh, test-live-check.sh): GitHub kept as
# files under $FAKE_GH_STATE. Every call is appended to calls.log as "<METHOD> <endpoint> <fields>". `--jq <filter>` (or -q)
# runs the answer through `jq -r <filter>`, as gh's own jq prints it.
#   refs/<ref>                 a ref made with POST git/refs (content: its sha); read by git/ref, listed by git/matching-refs,
#                              removed by DELETE
#   post-lost                  a number N: the next N ref POSTs make the ref but answer HTTP 502 (an answer lost on the way)
#   refuse-refs                present: every ref POST answers HTTP 403
#   on-lock-post               lines "<ref> <sha>": made right after the next ship-lock/* ref (another run announcing itself at
#                              the same moment), then the file is removed
#   runs/<id>                  a run: "<status> <run attempt> <title>"; "error" makes the API fail (HTTP 502); missing: HTTP 404;
#                              a completed run concludes "success" unless runs/<id>.conclusion says otherwise
#   train-validate             lines of Validate run ids: the Validate list of the n-th train branch asked for
#                              (actions/runs?branch=codex/train-...) answers the n-th id (the last one repeats); the branches
#                              asked for are appended to train-branches
#   train-marks-lost           a number N: once a train branch was asked for, the next N listings of every ship's train marks
#                              answer HTTP 502
#   train-validate-after       a run id: the Validate list of a train branch is empty until that run was read as completed
#   train-validate-late        a number N: after that, the next N Validate lists of a train branch are still empty
#   answers/<key>.<n>          the n-th answer of any other call (the last one repeats); <key> is "<METHOD> <endpoint>" with
#                              every character outside [A-Za-z0-9.-] turned into "_"; an answer "!HTTP <code>" fails with that
#                              status; no answer file: HTTP 404 (a POST: {})
set -u
state="${FAKE_GH_STATE:?}"
[[ "${1:-}" == api ]] || { echo "fake gh: only 'gh api' is faked" >&2; exit 2; }
shift
method=GET endpoint="" fields=() filter=""
while (($#)); do
  case "$1" in
    -X) method="$2"; shift 2 ;;
    -f) fields+=("$2"); shift 2 ;;
    -q|--jq) filter="$2"; shift 2 ;;
    *) endpoint="$1"; shift ;;
  esac
done
if [[ -n "$filter" ]]; then
  set -o pipefail
  again=(api -X "$method")
  for f in ${fields[@]+"${fields[@]}"}; do again+=(-f "$f"); done
  "$0" "${again[@]}" "$endpoint" | jq -r "$filter"
  exit
fi
mkdir -p "$state/refs" "$state/runs" "$state/answers"
printf '%s %s %s\n' "$method" "$endpoint" "${fields[*]:-}" >> "$state/calls.log"
field() { local f; for f in "${fields[@]}"; do [[ "$f" == "$1="* ]] && { printf '%s' "${f#*=}"; return; }; done; }
fail_with() { echo "{\"message\":\"$2\"}"; echo "gh: $2 (HTTP $1)" >&2; exit 1; }
path="${endpoint#repos/*/*/}"

case "$method $path" in
  "POST git/refs")
    [[ -f "$state/refuse-refs" ]] && fail_with 403 "Resource not accessible by integration"
    ref="$(field ref)" sha="$(field sha)"
    target="$state/${ref}"
    mkdir -p "$(dirname -- "$target")"
    (set -o noclobber; printf '%s\n' "$sha" > "$target") 2>/dev/null || fail_with 422 "Reference already exists"
    if [[ "$ref" == refs/heads/ship-lock/* && -f "$state/on-lock-post" ]]; then
      while read -r other other_sha; do
        mkdir -p "$(dirname -- "$state/$other")"
        printf '%s\n' "$other_sha" > "$state/$other"
      done < "$state/on-lock-post"
      rm -f "$state/on-lock-post"
    fi
    lost="$(cat "$state/post-lost" 2>/dev/null || echo 0)"
    if ((lost > 0)); then echo $((lost - 1)) > "$state/post-lost"; fail_with 502 "Bad Gateway"; fi
    echo "{\"ref\":\"$ref\"}"
    ;;
  "DELETE git/refs/"*)
    target="$state/refs/${path#git/refs/}"
    [[ -f "$target" ]] || fail_with 422 "Reference does not exist"
    rm -f "$target"
    ;;
  "GET git/ref/"*)
    target="$state/refs/${path#git/ref/}"
    [[ -f "$target" ]] || fail_with 404 "Not Found"
    jq -n -c --arg r "refs/${path#git/ref/}" --arg s "$(cat "$target")" '{ref: $r, object: {sha: $s}}'
    ;;
  "GET git/matching-refs/"*)
    prefix="${path#git/matching-refs/}"
    lost="$(cat "$state/train-marks-lost" 2>/dev/null || echo 0)"
    if [[ "$prefix" == heads/ship-train/ && -f "$state/train-branches" ]] && ((lost > 0)); then
      echo $((lost - 1)) > "$state/train-marks-lost"; fail_with 502 "Bad Gateway"
    fi
    # Every ref whose name starts with the prefix, as GitHub matches it ("heads/ship-" too, not only a folder).
    (cd "$state" && find refs -type f -path "refs/$prefix*" 2>/dev/null | sort) | jq -R -s -c 'split("\n") | map(select(length > 0) | {ref: .})'
    ;;
  "GET actions/runs?branch=codex/train-"*)
    [[ -f "$state/train-validate" ]] || fail_with 404 "Not Found"
    branch="${path#actions/runs?branch=}"
    branch="${branch%%&*}"
    touch "$state/train-branches"
    grep -qxF "$branch" "$state/train-branches" || echo "$branch" >> "$state/train-branches"
    [[ ! -f "$state/train-validate-after" ]] || { echo '{"workflow_runs":[]}'; exit 0; }
    late="$(cat "$state/train-validate-late" 2>/dev/null || echo 0)"
    if ((late > 0)); then echo $((late - 1)) > "$state/train-validate-late"; echo '{"workflow_runs":[]}'; exit 0; fi
    n="$(grep -nxF "$branch" "$state/train-branches" | cut -d: -f1)"
    id="$(sed -n "${n}p" "$state/train-validate")"
    [[ -n "$id" ]] || id="$(tail -1 "$state/train-validate")"
    printf '{"workflow_runs":[{"id":%s,"name":"Validate"}]}\n' "$id"
    ;;
  "GET actions/runs/"[0-9]*)
    id="${path#actions/runs/}"
    if [[ "$id" =~ ^[0-9]+$ ]]; then
      [[ -f "$state/runs/$id" ]] || fail_with 404 "Not Found"
      read -r status attempt title < "$state/runs/$id"
      [[ "$status" == error ]] && fail_with 502 "Bad Gateway"
      [[ "$status" == completed && "$(cat "$state/train-validate-after" 2>/dev/null)" == "$id" ]] && rm -f "$state/train-validate-after"
      conclusion="$(cat "$state/runs/$id.conclusion" 2>/dev/null || echo success)"
      jq -n -c --arg s "$status" --argjson a "$attempt" --arg t "${title:-Ship}" --argjson id "$id" --arg c "$conclusion" \
        '{id: $id, status: $s, run_attempt: $a, display_title: $t, conclusion: (if $s == "completed" then $c else null end)}'
      exit 0
    fi
    ;&
  "POST "*|"GET "*)
    key="$(printf '%s %s' "$method" "$path" | tr -c 'A-Za-z0-9.-' '_')"
    counter="$state/answers/$key.count"
    n=$(( $(cat "$counter" 2>/dev/null || echo 0) + 1 ))
    if [[ ! -f "$state/answers/$key.$n" ]]; then
      last="$(find "$state/answers" -name "$key.*" ! -name '*.count' 2>/dev/null | sed "s#.*\.##" | sort -n | tail -1)"
      [[ -n "$last" ]] || { [[ "$method" == POST ]] && { echo '{}'; exit 0; }; fail_with 404 "Not Found"; }
      n="$last"
    fi
    echo "$n" > "$counter"
    answer="$(cat "$state/answers/$key.$n")"
    [[ "$answer" =~ ^!HTTP\ ([0-9]{3})$ ]] && fail_with "${BASH_REMATCH[1]}" "Refused"
    printf '%s\n' "$answer"
    ;;
  *) fail_with 400 "fake gh: unhandled $method $path" ;;
esac
