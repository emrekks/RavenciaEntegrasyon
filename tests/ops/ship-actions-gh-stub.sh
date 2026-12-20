#!/usr/bin/env bash
# A fake `gh api` for the Ship workflow's script tests (tests/ops/test-ship-actions-*.sh, test-live-check.sh): GitHub kept as
# files under $FAKE_GH_STATE. Every call is appended to calls.log as "<METHOD> <endpoint> <fields>".
#   refs/<ref>                 a ref made with POST git/refs (content: its sha); listed by git/matching-refs, removed by DELETE
#   runs/<id>                  a run: "<status> <run attempt> <title>"; "error" makes the API fail (HTTP 502); missing: HTTP 404;
#                              a completed run concludes "success" unless runs/<id>.conclusion says otherwise
#   answers/<key>.<n>          the n-th answer of any other call (the last one repeats); <key> is "<METHOD> <endpoint>" with
#                              every character outside [A-Za-z0-9.-] turned into "_"; an answer "!HTTP <code>" fails with that
#                              status; no answer file: HTTP 404 (a POST: {})
set -u
state="${FAKE_GH_STATE:?}"
[[ "${1:-}" == api ]] || { echo "fake gh: only 'gh api' is faked" >&2; exit 2; }
shift
method=GET endpoint="" fields=()
while (($#)); do
  case "$1" in
    -X) method="$2"; shift 2 ;;
    -f) fields+=("$2"); shift 2 ;;
    *) endpoint="$1"; shift ;;
  esac
done
mkdir -p "$state/refs" "$state/runs" "$state/answers"
printf '%s %s %s\n' "$method" "$endpoint" "${fields[*]:-}" >> "$state/calls.log"
field() { local f; for f in "${fields[@]}"; do [[ "$f" == "$1="* ]] && { printf '%s' "${f#*=}"; return; }; done; }
fail_with() { echo "{\"message\":\"$2\"}"; echo "gh: $2 (HTTP $1)" >&2; exit 1; }
path="${endpoint#repos/*/*/}"

case "$method $path" in
  "POST git/refs")
    ref="$(field ref)" sha="$(field sha)"
    target="$state/${ref}"
    mkdir -p "$(dirname -- "$target")"
    (set -o noclobber; printf '%s\n' "$sha" > "$target") 2>/dev/null || fail_with 422 "Reference already exists"
    echo "{\"ref\":\"$ref\"}"
    ;;
  "DELETE git/refs/"*)
    target="$state/refs/${path#git/refs/}"
    [[ -f "$target" ]] || fail_with 422 "Reference does not exist"
    rm -f "$target"
    ;;
  "GET git/matching-refs/"*)
    prefix="${path#git/matching-refs/}"
    (cd "$state" && find "refs/${prefix%/}" -type f 2>/dev/null | sort) | jq -R -s -c 'split("\n") | map(select(length > 0) | {ref: .})'
    ;;
  "GET actions/runs/"[0-9]*)
    id="${path#actions/runs/}"
    if [[ "$id" =~ ^[0-9]+$ ]]; then
      [[ -f "$state/runs/$id" ]] || fail_with 404 "Not Found"
      read -r status attempt title < "$state/runs/$id"
      [[ "$status" == error ]] && fail_with 502 "Bad Gateway"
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
